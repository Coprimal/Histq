// Submodule writes: update (level by level), auto-update after a write, the submodule step of a clone, sync, add,
// remove, set URL and set branch. Each public operation takes the runner's write lane exactly once and only calls
// ExecAsync inside (and reads: the gate, the status of a submodule, its recorded commits); a nested level runs inside
// the same lane through its own GitOperations (SubmoduleAsync), never through a public operation. Nothing is journaled:
// the undo journal skips gitlinks.
//
// Safety: a typed URL (add, set URL) and paths are checked first (ValidateSubmoduleUrl, ValidateSubmodulePath) and
// always come after `--`, with `--literal-pathspecs`. A URL the repo provides is refused only for what git could run or
// read as an option (RequireStoredUrl); a local path, `file://`, `http://` and `git://` stay git's own protocol policy
// (`GIT_PROTOCOL_FROM_USER=0`: no file transport unless the user's config allows it), as on the Mac, except on Windows,
// where a host form (UNC, `\\?\`, `\\.\`, `file://host`) is refused everywhere and a drive form (`C:/x`,
// `file:///C:/x`) in `.gitmodules` (WindowsLocalUrl). That is checked
// for the `.gitmodules` URLs, read strictly (every value of a name), of this level's submodules an update with init
// initializes (before `init`, at each level, only for one not initialized yet: an initialized one keeps its config URL)
// or a sync touches (not the nested levels its `--recursive` copies; no `.gitmodules` file: no git); and right before
// an update or auto-update clones or fetches, for the URL git takes then (the config's `submodule.<name>.url` before a
// clone, every `remote.*.url` of the submodule before a fetch), both run with `GIT_PROTOCOL_FROM_USER=0`. Names come
// from `.gitmodules`, which the repo controls: they only build config keys and the `modules/<name>` folder, which
// ModulesFolder keeps inside the git folder. No `protocol.*.allow` is ever set here.
//
// Token: the gate (NetworkTarget.Submodule) decides per submodule, at the level whose `.gitmodules` names it, one level
// at a time (never `--recursive` on a git command that may fetch). The token reaches the network step alone: a fetch
// inside a submodule that already has a git folder, then a checkout without it (`--no-fetch`), so the submodule's own
// filters and hooks never see it; a submodule never cloned is cloned by `submodule update` in the gated environment (the
// new repo has no config of its own yet, and a fetch environment runs no hook). A submodule's configured `update` mode
// other than `checkout` (`rebase`, `merge`, `none`, `!command`) is skipped, except by a restoring update (discard), which
// puts the submodule back on its recorded commit as `submodule update --checkout` does.
//
// Junctions (security): Git for Windows takes a junction for a plain folder, so a write in or through a submodule
// folder that is (or holds) one deletes or overwrites the files it points at. Every operation but set branch (which
// only writes `.gitmodules`) refuses (GitOperationErrorKind.PathInsideLink), inside its lane, a submodule path below a
// folder link, a submodule folder that is a link, and a `.git` in it that is one, before anything reads or writes there
// (the gate included); and right before each write in the submodule's worktree (remove's `submodule deinit` and again
// its `git rm`, update's checkout at every level, sync and set URL, which write the submodule's config) also a folder
// link anywhere below its folder (RepoPath.FirstLinkIn, strict: a true Windows symlink too). A `modules/<name>` folder
// must have no link on its way from the git folder (ModulesFolder), and the one remove deletes has none below it,
// checked before `deinit` and again (its way too) right before the delete, whose walk never enters a link.
//
// Ported from SubmoduleOperations.swift at 888c259 (header 1-15, errors and results 18-102, autoUpdateSubmodules 113,
// updateSubmodules 131, cloneSubmodules 147, syncSubmodules 159, addSubmodule 171, removeSubmodule 188, setSubmoduleURL
// 204, setSubmoduleBranch 214, validateSubmoduleURL 228, validateSubmodulePath 249, modulesFolder 261, updateLevel 295,
// autoUpdateLevel 361, updateOne 410 and the helpers to 561; error messages from RepoSession.swift 7193-7205).
// Deviations: the junction guards above; a refusal (GitOperationError) stops an update instead of becoming one failed
// path (auto-update still records it as a failure and throws only cancellation); an update with init and sync also
// check the `.gitmodules` URLs, and an update or auto-update the config URL it clones from or the remote URLs it
// fetches from, each with RequireStoredUrl alone (the Mac checks only a typed URL: add, set URL), an update recording a
// refused one as a failure of its path; on Windows RequireStoredUrl also refuses a host form and, in `.gitmodules`, a
// drive form (a user decision, not on the Mac); sync refuses a path that is not a `.gitmodules` submodule path and
// does nothing without a `.gitmodules` file; ValidateSubmodulePath also applies RepoPath.IsSafe (on Windows no `\`, colon, reserved
// device name or NTFS-forbidden character); ValidateSubmoduleUrl (typed URLs only) also refuses an https or ssh
// authority or host that starts with `-`, and, on Windows, a drive path (`C:/x`, `C:x`) and a `\` before the colon,
// which the Mac's scp-like rule would let through, and any `\` in an https or ssh URL; ModulesFolder takes a
// RepoPath.IsSafe name and refuses any link on the way (the Mac resolves symlinks and accepts one that stays inside);
// the git folder must be local (GitDirOnShare); the `modules/<name>` folder is checked on every update (also of a
// checked-out submodule) before the gate reads it; read-only git files are made writable before the folder is deleted.
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Histq.Core;

/// <summary>The cases of <see cref="SubmoduleOperationError"/>.</summary>
public enum SubmoduleOperationErrorKind
{
    /// <summary>Not an <c>https://</c>, <c>ssh://</c>, scp-like (<c>user@host:path</c>) or <c>./</c> <c>../</c> relative
    /// URL, or one git could run as a command or a local path.</summary>
    InvalidURL,

    /// <summary>Empty, absolute, with a <c>.</c>, <c>..</c> or <c>.git</c> component, a leading <c>-</c> or a control
    /// character (on Windows also anything <see cref="RepoPath.IsSafe"/> refuses).</summary>
    InvalidPath,

    /// <summary>A submodule name that is empty, absolute or has a <c>..</c> component, or whose <c>modules/&lt;name&gt;</c>
    /// folder has a link on its way from the git folder.</summary>
    InvalidName,

    /// <summary><c>.gitmodules</c> has no (or more than one) submodule at this path.</summary>
    NotASubmodule,

    /// <summary>The <c>.git</c> in the folder at this path, or its <c>modules/&lt;name&gt;</c> folder, is no repository of
    /// its own, so git would work in the one around it.</summary>
    NotItsOwnRepository,
}

/// <summary>A submodule write refused before git ran. Equal when the kind and value are equal. Ported from
/// SubmoduleOperations.swift at 888c259 (SubmoduleOperationError; messages from RepoSession.swift 7193-7198).</summary>
public sealed class SubmoduleOperationError(SubmoduleOperationErrorKind kind, string value)
    : Exception(MessageFor(kind, value)), IEquatable<SubmoduleOperationError>
{
    public SubmoduleOperationErrorKind Kind { get; } = kind;

    /// <summary>The refused URL, path or name, raw (sanitize it for display); a <c>.gitmodules</c> URL comes
    /// sanitized.</summary>
    public string Value { get; } = value;

    public bool Equals(SubmoduleOperationError? other) =>
        other is not null && Kind == other.Kind && string.Equals(Value, other.Value, StringComparison.Ordinal);

    public override bool Equals(object? obj) => Equals(obj as SubmoduleOperationError);

    public override int GetHashCode() => HashCode.Combine(Kind, StringComparer.Ordinal.GetHashCode(Value));

    private static string MessageFor(SubmoduleOperationErrorKind kind, string value) => kind switch
    {
        SubmoduleOperationErrorKind.InvalidURL =>
            $"\"{value}\" is not a submodule URL Histq accepts (https, ssh or a relative path).",
        SubmoduleOperationErrorKind.InvalidPath => $"\"{value}\" is not a valid submodule folder.",
        SubmoduleOperationErrorKind.InvalidName => $"The submodule name \"{value}\" is not safe to use.",
        SubmoduleOperationErrorKind.NotItsOwnRepository => $"{value} has no usable repository of its own.",
        _ => $"{value} is not a submodule of this repository.",
    };
}

/// <summary>A submodule <see cref="GitOperations.UpdateSubmodulesAsync"/> left alone because its configured
/// <c>update</c> mode is not <c>checkout</c>.</summary>
/// <param name="Path">From the top of the repository (a nested one starts with its parents' paths).</param>
/// <param name="Mode"><c>rebase</c>, <c>merge</c>, <c>none</c> or <c>!command</c>.</param>
public sealed record SkippedSubmodule(string Path, string Mode);

/// <summary>
/// Some submodules failed to update; the others were updated. The message lists each failed path with git's words, then
/// those skipped for their update mode (RepoSession.swift 7200-7205); paths and words are raw: sanitize them to show
/// them.
/// </summary>
public sealed class SubmoduleUpdateFailure(
    IReadOnlyList<SubmoduleUpdateFailure.Failure> failures, IReadOnlyList<SkippedSubmodule> skipped)
    : Exception(MessageFor(failures, skipped)), IEquatable<SubmoduleUpdateFailure>
{
    /// <param name="Path">From the top of the repository; empty when the repository's own submodules could not be
    /// read (auto-update).</param>
    /// <param name="Message">Git's message.</param>
    public sealed record Failure(string Path, string Message);

    public IReadOnlyList<Failure> Failures { get; } = failures;

    /// <summary>The submodules skipped for their update mode (as <see cref="GitOperations.UpdateSubmodulesAsync"/>
    /// returns them on success).</summary>
    public IReadOnlyList<SkippedSubmodule> Skipped { get; } = skipped;

    public bool Equals(SubmoduleUpdateFailure? other) =>
        other is not null && Failures.SequenceEqual(other.Failures) && Skipped.SequenceEqual(other.Skipped);

    public override bool Equals(object? obj) => Equals(obj as SubmoduleUpdateFailure);

    public override int GetHashCode() => HashCode.Combine(Failures.Count, Skipped.Count);

    private static string MessageFor(IReadOnlyList<Failure> failures, IReadOnlyList<SkippedSubmodule> skipped)
    {
        var lines = failures.Select(failure => $"{failure.Path}: {failure.Message.Trim()}").ToList();
        if (skipped.Count > 0)
        {
            lines.Add("Skipped for their update mode: "
                + string.Join(", ", skipped.Select(entry => $"{entry.Path} ({entry.Mode})")) + ".");
        }

        return string.Join("\n", lines);
    }
}

/// <summary>What <see cref="GitOperations.AutoUpdateSubmodulesAsync"/> did after a write that moved gitlinks. Paths are
/// from the top of the repository. Equal when the three lists are equal, in order.</summary>
public sealed class SubmoduleAutoUpdate(
    IReadOnlyList<string>? updated = null, IReadOnlyList<SubmoduleAutoUpdate.Skip>? skipped = null,
    IReadOnlyList<SubmoduleUpdateFailure.Failure>? failed = null) : IEquatable<SubmoduleAutoUpdate>
{
    /// <summary>Why a submodule was left alone.</summary>
    public abstract record Reason
    {
        private Reason()
        {
        }

        /// <summary>The write added the gitlink: there was no commit to have sat at.</summary>
        public sealed record NotRecordedBefore : Reason;

        /// <summary>The configured <c>update</c> mode is not <c>checkout</c> (<c>rebase</c>, <c>merge</c>, <c>none</c>,
        /// <c>!command</c>).</summary>
        public sealed record UpdateMode(string Mode) : Reason;

        /// <summary>The checkout was not on the commit recorded before the write.</summary>
        public sealed record Moved : Reason;

        /// <summary>The checkout is on this branch, not detached.</summary>
        public sealed record OnBranch(string Branch) : Reason;

        /// <summary>The checkout has changes (untracked files included).</summary>
        public sealed record Dirty : Reason;
    }

    /// <summary>One submodule left alone, and why.</summary>
    public sealed record Skip(string Path, Reason Reason);

    public IReadOnlyList<string> Updated { get; } = updated ?? [];

    public IReadOnlyList<Skip> Skipped { get; } = skipped ?? [];

    /// <summary>An empty path: the repository's own submodules could not be read.</summary>
    public IReadOnlyList<SubmoduleUpdateFailure.Failure> Failed { get; } = failed ?? [];

    public bool Equals(SubmoduleAutoUpdate? other) =>
        other is not null
        && Updated.SequenceEqual(other.Updated, StringComparer.Ordinal)
        && Skipped.SequenceEqual(other.Skipped)
        && Failed.SequenceEqual(other.Failed);

    public override bool Equals(object? obj) => Equals(obj as SubmoduleAutoUpdate);

    public override int GetHashCode() => HashCode.Combine(Updated.Count, Skipped.Count, Failed.Count);
}

public sealed partial class GitOperations
{
    /// <summary>
    /// After a write that moved this repo's pointers: updates each submodule whose gitlink in the index changed from
    /// <paramref name="before"/> (the gitlinks of HEAD before the write, by path) only when it is checked out, detached,
    /// clean and still on its <paramref name="before"/> commit, with mode <c>checkout</c>; then the same, one level down,
    /// inside each updated one, all in one lane. A submodule already on its new commit, not initialized or not checked
    /// out is left out (never initialized or cloned); the others are skipped with a reason; a refusal (a link in its
    /// folder) is a failure. <paramref name="base"/> builds the read environment of each submodule, read in its own
    /// folder. Without <c>.gitmodules</c> it runs no git. Throws only <see cref="OperationCanceledException"/>
    /// (<paramref name="ct"/>, while it waits in the lane).
    /// </summary>
    public async Task<SubmoduleAutoUpdate> AutoUpdateSubmodulesAsync(
        IReadOnlyDictionary<string, string> before, IReadOnlyDictionary<string, string> @base,
        CancellationToken ct = default)
    {
        if (!HasGitmodules(Cwd))
        {
            return new SubmoduleAutoUpdate();
        }

        try
        {
            return await LaneAsync(ops => ops.AutoUpdateLevelAsync(before, @base, ""), ct).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return new SubmoduleAutoUpdate(failed: [new SubmoduleUpdateFailure.Failure("", Message(error))]);
        }
    }

    /// <summary>
    /// Updates the submodules at <paramref name="paths"/> (empty = every submodule of the repo) to the commit the index
    /// records, in one lane: <paramref name="initialize"/> runs <c>git submodule init</c> first,
    /// <paramref name="recursive"/> then does the same for every submodule of each updated one, level by level. Returns
    /// the submodules skipped for their update mode; throws <see cref="SubmoduleUpdateFailure"/> when some failed (the
    /// others are still updated; with <paramref name="initialize"/> a <c>.gitmodules</c> URL of a submodule not yet
    /// initialized that git could run or read as an option (<see cref="RequireStoredUrl"/>) is one, git not run for it,
    /// and so is such a config URL a clone or fetch would use; a local path, <c>file://</c>, <c>http://</c> or
    /// <c>git://</c> URL is left to git's protocol policy, except on Windows a host form anywhere and a drive form in
    /// <c>.gitmodules</c>), <see cref="SubmoduleOperationError"/> for a path that fails
    /// <see cref="ValidateSubmodulePath"/>, and <see cref="GitOperationError"/> (<see cref="GitOperationErrorKind.PathInsideLink"/>)
    /// when a submodule's folder is below a link, is one or holds one: the update stops there.
    /// </summary>
    public async Task<IReadOnlyList<SkippedSubmodule>> UpdateSubmodulesAsync(
        IReadOnlyList<string> paths, bool initialize, bool recursive, CancellationToken ct = default)
    {
        foreach (var path in paths)
        {
            ValidateSubmodulePath(path);
        }

        var report = await LaneAsync(ops => ops.UpdateLevelAsync(paths, initialize, recursive, ""), ct)
            .ConfigureAwait(false);
        return report.Failures.Count > 0 ? throw report : report.Skipped;
    }

    /// <summary>
    /// The submodule step of a clone: initializes and clones every submodule of the new repo at <paramref name="folder"/>,
    /// level by level (<c>UpdateSubmodulesAsync([], initialize: true, recursive: true)</c>), as
    /// <paramref name="profile"/> with <paramref name="credentials"/> only where the gate lets each one have them.
    /// <paramref name="progress"/> gets one line when it starts. Without <c>.gitmodules</c> it runs no git. Returns and
    /// throws as <see cref="UpdateSubmodulesAsync"/>.
    /// </summary>
    public static async Task<IReadOnlyList<SkippedSubmodule>> CloneSubmodulesAsync(
        string folder, GitRunner runner, Profile? profile, IReadOnlyDictionary<string, string> @base,
        IReadOnlyList<GitCredential> credentials, Action<string> progress, CancellationToken ct = default)
    {
        if (!HasGitmodules(folder))
        {
            return [];
        }

        progress("Cloning submodules\u2026");
        var ops = new GitOperations(runner, folder, profile, @base, credentials: credentials);
        return await ops.UpdateSubmodulesAsync([], initialize: true, recursive: true, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// <c>git submodule sync --recursive</c> of <paramref name="paths"/> (empty = every submodule), in one lane: the URLs
    /// of <c>.gitmodules</c> copied into the repo's config and each submodule's remote. It writes no file of a worktree
    /// and fetches nothing, but writes each submodule's config through its folder, so a path (every <c>.gitmodules</c>
    /// path that <see cref="ValidateSubmodulePath"/> accepts when <paramref name="paths"/> is empty) whose folder is
    /// below a link, is one or holds one is refused first (<see cref="GitOperationErrorKind.PathInsideLink"/>), then a
    /// <c>.gitmodules</c> URL of one of them that git could run or read as an option (<see cref="RequireStoredUrl"/>:
    /// <see cref="SubmoduleOperationErrorKind.InvalidURL"/>; a local path, <c>file://</c>, <c>http://</c> or <c>git://</c>
    /// URL is copied, as on the Mac, except on Windows a host or drive form). A given path that is not exactly the
    /// path of a <c>.gitmodules</c> entry (a folder above one included) is refused
    /// (<see cref="SubmoduleOperationErrorKind.NotASubmodule"/>). Without a <c>.gitmodules</c> file in the worktree (a
    /// link is none) it does nothing and runs no git.
    /// </summary>
    public Task SyncSubmodulesAsync(IReadOnlyList<string> paths, CancellationToken ct = default)
    {
        foreach (var path in paths)
        {
            ValidateSubmodulePath(path);
        }

        return LaneAsync(async ops =>
        {
            // Without the file the guards read nothing, while git would read `.gitmodules` from the index or HEAD.
            if (!HasGitmodules(ops.Cwd))
            {
                return;
            }

            var entries = (await ops.GitmodulesValuesAsync("path", strict: true).ConfigureAwait(false))
                .Where(entry => IsSubmodulePath(entry.Value))
                .ToList();
            // Git's pathspec also takes a folder for the submodules below it, which the checks below would miss.
            if (paths.FirstOrDefault(path => !entries.Any(entry => string.Equals(entry.Value, path, StringComparison.Ordinal)))
                is { } unknown)
            {
                throw new SubmoduleOperationError(SubmoduleOperationErrorKind.NotASubmodule, unknown);
            }

            var guarded = paths.Count > 0 ? paths : entries.Select(entry => entry.Value).ToList();
            foreach (var path in guarded)
            {
                ops.RequireSubmoduleFolder(path, "", walk: true);
            }

            var names = entries.Where(entry => guarded.Contains(entry.Value, StringComparer.Ordinal))
                .Select(entry => entry.Name)
                .ToHashSet(StringComparer.Ordinal);
            RequireGitmodulesUrls(await ops.GitmodulesValuesAsync("url", strict: true).ConfigureAwait(false), names);
            await ops.ExecAsync(["--literal-pathspecs", "submodule", "sync", "--recursive", "--", .. paths])
                .ConfigureAwait(false);
        }, ct);
    }

    /// <summary>
    /// Adds the repository at <paramref name="url"/> as a submodule at <paramref name="path"/> (staged), on
    /// <paramref name="branch"/> (null or empty = the remote's default), with its own submodules when
    /// <paramref name="recursive"/>, in one lane; it is left detached at its recorded commit, as an update leaves it. The
    /// clone runs without the token: <c>submodule add</c> also stages <c>.gitmodules</c> and the gitlink in this repo,
    /// which runs this repo's own clean filters (the user's own helpers still answer). Refused before git runs when the
    /// path's folder is below a link, is one or holds one (<see cref="GitOperationErrorKind.PathInsideLink"/>), or its
    /// <c>modules/&lt;path&gt;</c> folder has a link on its way (<see cref="SubmoduleOperationErrorKind.InvalidName"/>);
    /// the update that follows the add checks the new folder again before its checkout (a refusal then leaves the
    /// submodule added and staged). Throws <see cref="SubmoduleUpdateFailure"/> when only the update of its own
    /// submodules failed.
    /// </summary>
    public async Task AddSubmoduleAsync(
        string url, string path, string? branch, bool recursive, CancellationToken ct = default)
    {
        ValidateSubmoduleUrl(url);
        ValidateSubmodulePath(path);
        if (!string.IsNullOrEmpty(branch))
        {
            await ValidateBranchNameAsync(branch).ConfigureAwait(false);
        }

        var report = await LaneAsync(async ops =>
        {
            ops.RequireSubmoduleFolder(path, "", walk: true);
            // Git names a new submodule after its path.
            ModulesFolder(path, await ops.GitDirAsync().ConfigureAwait(false));
            string[] branchFlags = string.IsNullOrEmpty(branch) ? [] : ["-b", branch];
            await ops.ExecAsync(["submodule", "add", .. branchFlags, "--", url, path], network: true).ConfigureAwait(false);
            // Moves HEAD only: the same commit, no file written.
            var added = await ops.SubmoduleAsync(path).ConfigureAwait(false);
            await added.ExecAsync(["checkout", "-q", "--detach"]).ConfigureAwait(false);
            return await ops.UpdateLevelAsync([path], initialize: true, recursive, "").ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
        if (report.Failures.Count > 0)
        {
            throw report;
        }
    }

    /// <summary>
    /// Removes the submodule at <paramref name="path"/> completely, in one lane: <c>deinit</c>, <c>git rm</c> (the
    /// removal stays staged: gitlink and <c>.gitmodules</c> entry) and its <c>modules/&lt;name&gt;</c> git folder.
    /// Without <paramref name="force"/>, local changes in the submodule make git refuse (thrown, nothing removed).
    /// Refused before git runs, also with <paramref name="force"/>, when the path is no submodule
    /// (<see cref="SubmoduleOperationErrorKind.NotASubmodule"/>), its name is not safe
    /// (<see cref="SubmoduleOperationErrorKind.InvalidName"/>), or its folder or its <c>modules/&lt;name&gt;</c> folder
    /// is below a link, is one or holds one (<see cref="GitOperationErrorKind.PathInsideLink"/>; a link on the way to
    /// the git folder: <see cref="SubmoduleOperationErrorKind.InvalidName"/>); both are checked again after
    /// <c>deinit</c> (the folder, before <c>git rm</c>) and after <c>git rm</c> (the git folder and its way, before it
    /// is deleted), a refusal then leaving what ran so far.
    /// </summary>
    public Task RemoveSubmoduleAsync(string path, bool force, CancellationToken ct = default)
    {
        ValidateSubmodulePath(path);
        return LaneAsync(async ops =>
        {
            var name = (await ops.SubmoduleNamesAsync().ConfigureAwait(false)).GetValueOrDefault(path)
                ?? throw new SubmoduleOperationError(SubmoduleOperationErrorKind.NotASubmodule, path);
            var gitDir = await ops.GitDirAsync().ConfigureAwait(false);
            var modules = ModulesFolder(name, gitDir);
            ops.RequireSubmoduleFolder(path, "", walk: true);
            if (RepoPath.Lstat(modules) == RepoPath.EntryKind.Directory && RepoPath.FirstLinkIn(modules) is { } link)
            {
                throw new GitOperationError(GitOperationErrorKind.PathInsideLink, link);
            }

            string[] forceFlag = force ? ["-f"] : [];
            await ops.ExecAsync(["--literal-pathspecs", "submodule", "deinit", "-q", .. forceFlag, "--", path])
                .ConfigureAwait(false);
            ops.RequireSubmoduleFolder(path, "", walk: true);
            await ops.ExecAsync(["--literal-pathspecs", "rm", "-q", .. forceFlag, "--", path]).ConfigureAwait(false);
            // Again: a folder on its way may have become a link since.
            DeleteGitFolder(ModulesFolder(name, gitDir));
        }, ct);
    }

    /// <summary>
    /// Sets the URL of the submodule at <paramref name="path"/> in <c>.gitmodules</c>, in one lane; <c>set-url</c> syncs
    /// it into the repo's config and the submodule's remote itself, so the path is refused as
    /// <see cref="SyncSubmodulesAsync"/> refuses it.
    /// </summary>
    public Task SetSubmoduleUrlAsync(string path, string url, CancellationToken ct = default)
    {
        ValidateSubmodulePath(path);
        ValidateSubmoduleUrl(url);
        return LaneAsync(async ops =>
        {
            ops.RequireSubmoduleFolder(path, "", walk: true);
            await ops.ExecAsync(["--literal-pathspecs", "submodule", "set-url", "--", path, url]).ConfigureAwait(false);
        }, ct);
    }

    /// <summary>Sets the branch of the submodule at <paramref name="path"/> in <c>.gitmodules</c>, in one lane; an empty
    /// <paramref name="branch"/> removes it (the remote's default).</summary>
    public async Task SetSubmoduleBranchAsync(string path, string branch, CancellationToken ct = default)
    {
        ValidateSubmodulePath(path);
        if (branch.Length > 0)
        {
            await ValidateBranchNameAsync(branch).ConfigureAwait(false);
        }

        string[] flags = branch.Length == 0 ? ["-d"] : ["-b", branch];
        await LaneAsync(ops => ops.ExecAsync(["--literal-pathspecs", "submodule", "set-branch", .. flags, "--", path]), ct)
            .ConfigureAwait(false);
    }

    // Validation.

    /// <summary>
    /// A typed submodule URL (add, set URL; a URL the repo provides gets <see cref="RequireStoredUrl"/>):
    /// <c>https://</c>, <c>ssh://</c>, scp-like <c>[user@]host:path</c>, or relative <c>./</c> <c>../</c> (resolved
    /// against this repo's remote). Refused (<see cref="SubmoduleOperationErrorKind.InvalidURL"/>):
    /// empty, a leading <c>-</c>, control characters, an <c>https://</c> or <c>ssh://</c> authority or host that starts
    /// with <c>-</c> (<c>ssh://-oProxyCommand=x/p</c>, <c>ssh://user@-x/p</c>), <c>&lt;transport&gt;::</c>
    /// (<c>ext::</c>, <c>fd::</c>), <c>file://</c> and every other scheme (<c>http://</c>, <c>git://</c>), absolute or
    /// <c>~</c> local paths, and on Windows a drive path (<c>C:/x</c>, <c>C:x</c>: git takes a one-letter host for a
    /// drive), a <c>\</c> before the colon or any <c>\</c> in an <c>https://</c> or <c>ssh://</c> URL.
    /// </summary>
    public static void ValidateSubmoduleUrl(string url)
    {
        var invalid = new SubmoduleOperationError(SubmoduleOperationErrorKind.InvalidURL, url);
        if (url.Length == 0 || url.StartsWith('-') || HasControlCharacter(url))
        {
            throw invalid;
        }

        // `<transport>::<address>` runs git's remote helper `git-remote-<transport>`.
        if (TransportPrefix().IsMatch(url))
        {
            throw invalid;
        }

        if (url.StartsWith("https://", StringComparison.Ordinal) || url.StartsWith("ssh://", StringComparison.Ordinal))
        {
            // ssh gets `[user@]host` as one argument: neither it nor the host may read as an option.
            var rest = url[(url.IndexOf("://", StringComparison.Ordinal) + 3)..];
            var authority = rest.Split('/')[0];
            if (authority.StartsWith('-') || authority.Split('@')[^1].TrimStart('[').StartsWith('-'))
            {
                throw invalid;
            }

            // Git for Windows may take a `\` for a separator, which would end the authority somewhere else.
            if (OperatingSystem.IsWindows() && url.Contains('\\', StringComparison.Ordinal))
            {
                throw invalid;
            }

            return;
        }

        if (url.StartsWith("./", StringComparison.Ordinal) || url.StartsWith("../", StringComparison.Ordinal))
        {
            return;
        }

        // Any other `scheme://`, or a local path.
        var colon = url.IndexOf(':', StringComparison.Ordinal);
        if (url.Contains("://", StringComparison.Ordinal) || url.StartsWith('/') || url.StartsWith('~') || colon < 0)
        {
            throw invalid;
        }

        // scp-like: no `/` before the first `:` (git reads it as a path otherwise), a host that is no ssh option.
        var address = url[..colon];
        var host = address.Split('@')[^1];
        if (address.Contains('/', StringComparison.Ordinal) || host.Length == 0 || host.StartsWith('-'))
        {
            throw invalid;
        }

        // Git for Windows reads `C:...` as a drive path, and `\` separates folders there.
        if (OperatingSystem.IsWindows()
            && ((address.Length == 1 && char.IsAsciiLetter(address[0])) || address.Contains('\\', StringComparison.Ordinal)))
        {
            throw invalid;
        }
    }

    /// <summary>
    /// A submodule path, relative to the top of the repo: not empty, no leading <c>-</c>, no control characters, not
    /// absolute, and no empty, <c>.</c>, <c>..</c> or <c>.git</c> (in any case) component; and
    /// <see cref="RepoPath.IsSafe"/> by the host's rules (on Windows also no <c>\</c>, colon, reserved device name,
    /// NTFS-forbidden character or trailing dot or space). Else <see cref="SubmoduleOperationErrorKind.InvalidPath"/>.
    /// </summary>
    public static void ValidateSubmodulePath(string path)
    {
        if (!IsSubmodulePath(path))
        {
            throw new SubmoduleOperationError(SubmoduleOperationErrorKind.InvalidPath, path);
        }
    }

    /// <summary>
    /// The git folder of submodule <paramref name="name"/>: <c>&lt;gitDir&gt;/modules/&lt;name&gt;</c>, where
    /// <paramref name="gitDir"/> is the folder git keeps <c>modules</c> in (<c>rev-parse --git-path modules</c>: the
    /// worktree's own git folder in a linked worktree). Refuses (<see cref="SubmoduleOperationErrorKind.InvalidName"/>) a
    /// name <see cref="RepoPath.IsSafe"/> refuses (empty, absolute, a <c>.</c>, <c>..</c> or empty component; on Windows
    /// also <c>\</c> or a colon), and a folder with a link (a symlink, a junction, a mount point) anywhere on its way
    /// from <paramref name="gitDir"/>, itself included, read without following links: it would lead outside
    /// <c>&lt;gitDir&gt;/modules/</c>.
    /// </summary>
    public static string ModulesFolder(string name, string gitDir)
    {
        var invalid = new SubmoduleOperationError(SubmoduleOperationErrorKind.InvalidName, name);
        if (!RepoPath.IsSafe(name))
        {
            throw invalid;
        }

        var relative = "modules/" + name;
        var folder = Path.Combine(gitDir, "modules", name.Replace('/', Path.DirectorySeparatorChar));
        if (RepoPath.IsBelowLink(gitDir, relative)
            || RepoPath.Lstat(folder) is RepoPath.EntryKind.Link or RepoPath.EntryKind.Other)
        {
            throw invalid;
        }

        return folder;
    }

    // Helpers.

    /// <summary>
    /// Updates one level (<paramref name="paths"/> of this repo, empty = all), then, when <paramref name="recursive"/>,
    /// the submodules of each updated one. Only calls ExecAsync (and the gate): it runs inside the caller's lane.
    /// <paramref name="restoring"/> (discard): the configured update mode is not skipped, and a submodule that is not
    /// initialized but checked out away from its recorded commit is a failure, not left alone. With
    /// <paramref name="initialize"/>, a <c>.gitmodules</c> URL <see cref="RequireStoredUrl"/> refuses is a failure of its
    /// path, checked before <c>init</c> of a submodule not yet initialized; so is a URL <see cref="UpdateOneAsync"/> refuses right before a clone or
    /// fetch (nothing is checked when nothing is fetched). A refusal (<see cref="GitOperationError"/>) is thrown, not
    /// recorded.
    /// </summary>
    internal async Task<SubmoduleUpdateFailure> UpdateLevelAsync(
        IReadOnlyList<string> paths, bool initialize, bool recursive, string prefix, bool restoring = false)
    {
        var failures = new List<SubmoduleUpdateFailure.Failure>();
        var skipped = new List<SkippedSubmodule>();
        var entries = await SubmoduleEntriesAsync().ConfigureAwait(false);
        var targets = new List<SubmoduleEntry>();
        if (paths.Count == 0)
        {
            targets.AddRange(entries);
        }
        else
        {
            foreach (var path in paths)
            {
                if (entries.FirstOrDefault(entry => string.Equals(entry.Path, path, StringComparison.Ordinal)) is { } entry)
                {
                    targets.Add(entry);
                }
                else
                {
                    failures.Add(new SubmoduleUpdateFailure.Failure(prefix + path, $"No submodule at {path}."));
                }
            }
        }

        var updated = new List<string>();
        var urls = initialize && targets.Count > 0
            ? await GitmodulesValuesAsync("url", strict: true).ConfigureAwait(false)
            : [];
        foreach (var target in targets)
        {
            try
            {
                if (!restoring && await UpdateModeAsync(target.Name).ConfigureAwait(false) is { } mode && mode != "checkout")
                {
                    skipped.Add(new SkippedSubmodule(prefix + target.Path, mode));
                    continue;
                }

                if (!initialize && !await IsInitializedAsync(target.Name).ConfigureAwait(false))
                {
                    // Not initialized: left alone, as git does (a git folder a deinit left is not fetched into).
                    if (restoring && await CheckoutHeadAsync(target.Path).ConfigureAwait(false) != target.Commit)
                    {
                        failures.Add(new SubmoduleUpdateFailure.Failure(
                            prefix + target.Path, $"The submodule at {target.Path} is not initialized."));
                    }

                    continue;
                }

                if (initialize)
                {
                    // Before `init` copies it into the config (an initialized one keeps its config URL): a failure of
                    // this path.
                    if (!await IsInitializedAsync(target.Name).ConfigureAwait(false))
                    {
                        RequireGitmodulesUrls(urls, [target.Name]);
                    }

                    await ExecAsync(["--literal-pathspecs", "submodule", "init", "-q", "--", target.Path])
                        .ConfigureAwait(false);
                }

                await UpdateOneAsync(target, prefix).ConfigureAwait(false);
                updated.Add(target.Path);
            }
            catch (Exception error) when (error is not (OperationCanceledException or GitOperationError))
            {
                failures.Add(new SubmoduleUpdateFailure.Failure(prefix + target.Path, Message(error)));
            }
        }

        if (!recursive)
        {
            return new SubmoduleUpdateFailure(failures, skipped);
        }

        foreach (var path in updated)
        {
            var folder = FolderOf(path);
            // Without its own `.git` (read without following links), git would walk up and read this repo again.
            if (!SubmoduleReader.IsCheckout(folder, Cwd))
            {
                continue;
            }

            try
            {
                var nested = await (await SubmoduleAsync(path).ConfigureAwait(false))
                    .UpdateLevelAsync([], initialize, recursive: true, prefix + path + "/").ConfigureAwait(false);
                failures.AddRange(nested.Failures);
                skipped.AddRange(nested.Skipped);
            }
            catch (Exception error) when (error is not (OperationCanceledException or GitOperationError))
            {
                failures.Add(new SubmoduleUpdateFailure.Failure(prefix + path, Message(error)));
            }
        }

        return new SubmoduleUpdateFailure(failures, skipped);
    }

    /// <summary>One level of <see cref="AutoUpdateSubmodulesAsync"/>. Only calls ExecAsync (and reads in the
    /// submodules' own folders): it runs inside the caller's lane. Throws only when this level's submodules cannot be
    /// listed.</summary>
    private async Task<SubmoduleAutoUpdate> AutoUpdateLevelAsync(
        IReadOnlyDictionary<string, string> before, IReadOnlyDictionary<string, string> @base, string prefix)
    {
        var updated = new List<string>();
        var skipped = new List<SubmoduleAutoUpdate.Skip>();
        var failed = new List<SubmoduleUpdateFailure.Failure>();
        var changed = (await SubmoduleEntriesAsync().ConfigureAwait(false))
            .Where(entry => !before.TryGetValue(entry.Path, out var old) || old != entry.Commit);
        foreach (var target in changed)
        {
            var folder = FolderOf(target.Path);
            void Skip(SubmoduleAutoUpdate.Reason reason) => skipped.Add(new SubmoduleAutoUpdate.Skip(prefix + target.Path, reason));
            try
            {
                if (!SubmoduleReader.IsCheckout(folder, Cwd) || !await IsInitializedAsync(target.Name).ConfigureAwait(false))
                {
                    continue;
                }

                WorkingStatus status;
                try
                {
                    await SubmoduleAsync(target.Path).ConfigureAwait(false);
                    var readEnv = await GitInvocation.ReadEnvironmentAsync(
                        null, SubmoduleReader.OwnRepository(@base, folder), Runner, folder).ConfigureAwait(false);
                    status = await StatusReader.ReadAsync(Runner, folder, readEnv).ConfigureAwait(false);
                }
                catch (GitError error) when (error.Kind is not (GitErrorKind.Timeout or GitErrorKind.RefusedPlace))
                {
                    // A `.git` git cannot read (as SubmoduleReader lists it): not checked out.
                    continue;
                }
                catch (SubmoduleOperationError error) when (error.Kind == SubmoduleOperationErrorKind.NotItsOwnRepository)
                {
                    continue;
                }

                if (status.Branch.Commit is not { } head || head == target.Commit)
                {
                    continue;
                }

                if (!before.TryGetValue(target.Path, out var old))
                {
                    Skip(new SubmoduleAutoUpdate.Reason.NotRecordedBefore());
                    continue;
                }

                if (await UpdateModeAsync(target.Name).ConfigureAwait(false) is { } mode && mode != "checkout")
                {
                    Skip(new SubmoduleAutoUpdate.Reason.UpdateMode(mode));
                    continue;
                }

                if (head != old)
                {
                    Skip(new SubmoduleAutoUpdate.Reason.Moved());
                    continue;
                }

                if (status.Branch.Name is { } branch)
                {
                    Skip(new SubmoduleAutoUpdate.Reason.OnBranch(branch));
                    continue;
                }

                if (status.Entries.Count > 0)
                {
                    Skip(new SubmoduleAutoUpdate.Reason.Dirty());
                    continue;
                }

                await UpdateOneAsync(target, prefix).ConfigureAwait(false);
                updated.Add(prefix + target.Path);
                var nestedBefore = await SubmoduleReader.RecordedAsync(
                    Runner, folder, SubmoduleReader.OwnRepository(@base, folder), old).ConfigureAwait(false);
                var nested = await (await SubmoduleAsync(target.Path).ConfigureAwait(false))
                    .AutoUpdateLevelAsync(nestedBefore, @base, prefix + target.Path + "/").ConfigureAwait(false);
                updated.AddRange(nested.Updated);
                skipped.AddRange(nested.Skipped);
                failed.AddRange(nested.Failed);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                failed.Add(new SubmoduleUpdateFailure.Failure(prefix + target.Path, Message(error)));
            }
        }

        return new SubmoduleAutoUpdate(updated, skipped, failed);
    }

    /// <summary>
    /// Checks out the recorded commit of one submodule of this level, fetching only what is missing. Before the gate
    /// reads the submodule: its folder (not below a link, not one, its <c>.git</c> not one) and its
    /// <c>modules/&lt;name&gt;</c> folder (<see cref="ModulesFolder"/>) are checked; right before the checkout, a folder
    /// link anywhere below its folder is refused too. Right before a clone, the config's <c>submodule.&lt;name&gt;.url</c>
    /// values, and before a fetch every <c>remote.*.url</c> of the submodule, are refused when
    /// <see cref="RequireStoredUrl"/> refuses one (<see cref="SubmoduleOperationErrorKind.InvalidURL"/>).
    /// </summary>
    private async Task UpdateOneAsync(SubmoduleEntry target, string prefix)
    {
        RequireSubmoduleFolder(target.Path, prefix, walk: false);
        var modules = ModulesFolder(target.Name, await GitDirAsync().ConfigureAwait(false));
        var decision = await TokenDecisionAsync(new GitInvocation.NetworkTarget.Submodule(target.Path)).ConfigureAwait(false);
        // The credentials the gate matched for this submodule's URLs; null = no token.
        var matched = decision is GitInvocation.TokenDecision.Attach attach && Credential is not null
            ? attach.Credentials
            : null;
        var worktree = FolderOf(target.Path);
        // Nothing may be cloned over a `.git` or a git folder that is there already.
        var sub = SubmoduleReader.IsCheckout(worktree, Cwd) ? await SubmoduleAsync(target.Path).ConfigureAwait(false)
            : RepoPath.Lstat(Path.Combine(worktree, ".git")) != RepoPath.EntryKind.Missing
                ? throw new SubmoduleOperationError(SubmoduleOperationErrorKind.NotItsOwnRepository, target.Path)
            : RepoPath.Lstat(modules) == RepoPath.EntryKind.Directory
                ? await SubmoduleAsync(target.Path, modules).ConfigureAwait(false)
            : null;
        string[] checkout = ["--literal-pathspecs", "submodule", "update", "--checkout"];
        if (sub is null)
        {
            // Not cloned yet: the clone is the network step, so `submodule update` itself runs in the gated
            // environment. The new repo has no config of its own yet and a fetch environment runs no hook, so nothing
            // the submodule could configure sees the token.
            RequireSubmoduleFolder(target.Path, prefix, walk: true);
            // Git clones from the URL `init` (or the user) put in this repo's config.
            await RequireStoredUrlsAsync(["--get-all", $"submodule.{target.Name}.url"], keyed: false).ConfigureAwait(false);
            var cloneEnv = matched is null
                ? null
                : TokenEnvironment(new GitInvocation.NetworkKind.Fetch(), Credential!, matched);
            await WithheldExecAsync(decision, () => ExecAsync([.. checkout, "--", target.Path], network: true,
                extraEnv: NotFromUser, environment: cloneEnv)).ConfigureAwait(false);
            return;
        }

        // Already cloned: its own config (filters, hooks) would run on checkout, so only the fetch, inside it, gets the
        // token; the checkout then runs without it and without fetching.
        if (!await sub.HasCommitAsync(target.Commit).ConfigureAwait(false))
        {
            // Every remote's: the fetch takes its branch's remote, the only one or `origin`; a sync may have set them.
            await sub.RequireStoredUrlsAsync(["--get-regexp", @"^remote\..*\.url$"], keyed: true).ConfigureAwait(false);
            var fetchEnv = matched is null
                ? null
                : TokenEnvironment(new GitInvocation.NetworkKind.Fetch(), sub.Credential!, matched);
            await WithheldExecAsync(decision, async () =>
            {
                await sub.ExecAsync(["fetch", "--no-recurse-submodules"], network: true, extraEnv: NotFromUser,
                    environment: fetchEnv).ConfigureAwait(false);
                if (!await sub.HasCommitAsync(target.Commit).ConfigureAwait(false))
                {
                    // Not on any fetched ref: by its id, from the only remote (else `origin`), as git does.
                    var remotes = await GitInvocation.RemoteNamesAsync(sub.Runner, sub.Cwd, sub.Env).ConfigureAwait(false);
                    var remote = remotes.Count == 1 ? remotes[0] : "origin";
                    await sub.ExecAsync(
                        ["fetch", "--no-recurse-submodules", "--end-of-options", remote, target.Commit], network: true,
                        extraEnv: NotFromUser, environment: fetchEnv).ConfigureAwait(false);
                }

                return true;
            }).ConfigureAwait(false);
        }

        RequireSubmoduleFolder(target.Path, prefix, walk: true);
        await ExecAsync([.. checkout, "--no-fetch", "--", target.Path]).ConfigureAwait(false);
    }

    /// <summary>
    /// Inside the lane, before git reads or writes the submodule at <paramref name="path"/> of this level: refuses with
    /// <see cref="GitOperationErrorKind.PathInsideLink"/> (the value from the top of the repository:
    /// <paramref name="prefix"/> + path) when a folder on its way is a link or the path is not plain
    /// (<see cref="RepoPath.IsBelowLink"/>), its folder is a link (or cannot be read) or holds a <c>.git</c> that is one,
    /// and with <paramref name="walk"/> (right before a write in it) when a folder link lies anywhere below its folder
    /// (<see cref="RepoPath.FirstLinkIn"/>, strict). A missing folder, or a file at the path (git refuses it), passes.
    /// </summary>
    private void RequireSubmoduleFolder(string path, string prefix, bool walk)
    {
        if (RepoPath.IsBelowLink(Cwd, path))
        {
            throw new GitOperationError(GitOperationErrorKind.PathInsideLink, prefix + path);
        }

        var folder = FolderOf(path);
        switch (RepoPath.Lstat(folder))
        {
            case RepoPath.EntryKind.Missing or RepoPath.EntryKind.File:
                return;
            case RepoPath.EntryKind.Directory:
                break;
            default:
                throw new GitOperationError(GitOperationErrorKind.PathInsideLink, prefix + path);
        }

        if (RepoPath.Lstat(Path.Combine(folder, ".git")) is RepoPath.EntryKind.Link or RepoPath.EntryKind.Other)
        {
            throw new GitOperationError(GitOperationErrorKind.PathInsideLink, prefix + path + "/.git");
        }

        if (walk && RepoPath.FirstLinkIn(folder) is { } link)
        {
            throw new GitOperationError(
                GitOperationErrorKind.PathInsideLink,
                prefix + Path.GetRelativePath(Cwd, link).Replace(Path.DirectorySeparatorChar, '/'));
        }
    }

    /// <summary>The operations run in the submodule at <paramref name="path"/> of this level: in its worktree, or in
    /// <paramref name="gitFolder"/>. The ceiling (<c>GIT_CEILING_DIRECTORIES</c>,
    /// <see cref="SubmoduleReader.OwnRepository"/>) is in every environment: the write, the network and the credential's
    /// base (so the gate's listings stop there too). It keeps git from walking up into this repo when the <c>.git</c>
    /// there is no repository, but not always: git splits it at <c>;</c> (<c>:</c> on the Mac). So git itself must first
    /// say that the folder is the top of its own repository, else this throws
    /// <see cref="SubmoduleOperationErrorKind.NotItsOwnRepository"/>, or git's <see cref="GitError"/>. No
    /// journal.</summary>
    private async Task<GitOperations> SubmoduleAsync(string path, string? gitFolder = null)
    {
        var folder = gitFolder ?? FolderOf(path);
        var ops = new GitOperations(Runner, folder, SubmoduleReader.OwnRepository(Env, folder), journal: null,
            SubmoduleReader.OwnRepository(NetworkEnv, folder),
            Credential is { } credential
                ? credential with { Base = SubmoduleReader.OwnRepository(credential.Base, folder) }
                : null,
            NetworkTimeout);
        // The way up to the top of the worktree; for a git folder, itself.
        var (question, own) = gitFolder is null ? ("--show-cdup", "") : ("--git-dir", ".");
        var answer = await ops.ExecAsync(["rev-parse", question]).ConfigureAwait(false);
        return answer.Text.TrimEnd('\n', '\r') == own && answer.Text.Length > 0
            ? ops
            : throw new SubmoduleOperationError(SubmoduleOperationErrorKind.NotItsOwnRepository, path);
    }

    /// <summary>The full path of the submodule at <paramref name="path"/> (<c>/</c>-separated) of this level.</summary>
    private string FolderOf(string path) => Path.Combine(Cwd, path.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>The commit checked out in the submodule at <paramref name="path"/> of this level; null without a
    /// checkout (<see cref="SubmoduleReader.IsCheckout"/>, no link followed) or a commit.</summary>
    private async Task<string?> CheckoutHeadAsync(string path)
    {
        var folder = FolderOf(path);
        if (!SubmoduleReader.IsCheckout(folder, Cwd))
        {
            return null;
        }

        var sub = await SubmoduleAsync(path).ConfigureAwait(false);
        var result = await sub.ExecAsync(["rev-parse", "--verify", "-q", "HEAD"], allowedExitCodes: [0, 1])
            .ConfigureAwait(false);
        return result.ExitCode == 0 ? result.Text.Trim('\n', '\r') : null;
    }

    /// <summary>Whether this repo has <paramref name="commit"/>, without a lazy fetch.</summary>
    private async Task<bool> HasCommitAsync(string commit)
    {
        try
        {
            var result = await ExecAsync(
                ["cat-file", "-e", commit + "^{commit}"], allowedExitCodes: [0, 1, 128],
                extraEnv: new Dictionary<string, string> { ["GIT_NO_LAZY_FETCH"] = "1" }).ConfigureAwait(false);
            return result.ExitCode == 0;
        }
        catch (GitError)
        {
            return false;
        }
    }

    /// <summary>The folder git keeps <c>modules</c> in (<c>rev-parse --git-path modules</c>, absolute, made native);
    /// <see cref="GitOperationErrorKind.GitDirOnShare"/> when it is on a share the worktree is not on.</summary>
    private async Task<string> GitDirAsync()
    {
        var printed = (await ExecAsync(["rev-parse", "--path-format=absolute", "--git-path", "modules"]).ConfigureAwait(false))
            .Text.TrimEnd('\n', '\r');
        var modules = LocalPath(printed, Cwd) ?? throw new GitOperationError(GitOperationErrorKind.GitDirOnShare);
        return Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(modules))
            ?? throw new GitOperationError(GitOperationErrorKind.GitDirOnShare);
    }

    /// <summary>Whether <c>submodule.&lt;name&gt;.url</c> is in this repo's config (<c>git submodule init</c> ran).</summary>
    private async Task<bool> IsInitializedAsync(string name) =>
        (await ExecAsync(["config", "--get", $"submodule.{name}.url"], allowedExitCodes: [0, 1]).ConfigureAwait(false))
        .ExitCode == 0;

    /// <summary><c>submodule.&lt;name&gt;.update</c> from the repo's config, else from <c>.gitmodules</c>; null when
    /// neither sets it.</summary>
    private async Task<string?> UpdateModeAsync(string name)
    {
        var key = $"submodule.{name}.update";
        string[][] sources = [[], ["--no-includes", "--file", ".gitmodules"]];
        foreach (var source in sources)
        {
            var result = await ExecAsync(["config", .. source, "--get", key], allowedExitCodes: [0, 1]).ConfigureAwait(false);
            if (result.ExitCode == 0)
            {
                return result.Text.Trim('\n', '\r');
            }
        }

        return null;
    }

    /// <summary>
    /// The <c>.gitmodules</c> entries of <paramref name="variable"/> (<c>submodule.&lt;name&gt;.&lt;variable&gt;</c>:
    /// <c>path</c>, <c>url</c>), name and value, every value of a name, in file order; empty without the file. A record
    /// that is not valid UTF-8 is skipped, or with <paramref name="strict"/> throws
    /// <see cref="GitOperationErrorKind.UnreadablePath"/> (a guard must not skip what it cannot read).
    /// </summary>
    private async Task<List<(string Name, string Value)>> GitmodulesValuesAsync(string variable, bool strict)
    {
        var entries = new List<(string Name, string Value)>();
        if (!HasGitmodules(Cwd))
        {
            return entries;
        }

        var output = (await ExecAsync(
            ["config", "-z", "--no-includes", "--file", ".gitmodules", "--get-regexp", $@"^submodule\..*\.{variable}$"],
            allowedExitCodes: [0, 1]).ConfigureAwait(false)).Stdout;
        const string section = "submodule.";
        var suffix = "." + variable;
        // `<key>\n<value>\0` per entry.
        foreach (var memory in GitInvocation.SplitOnNul(output))
        {
            var record = memory.Span;
            var newline = record.IndexOf((byte)'\n');
            if (newline < 0)
            {
                continue;
            }

            var key = GitInvocation.DecodeUTF8(record[..newline]);
            var value = strict ? RepoPath.DecodeListed(record[(newline + 1)..]) : GitInvocation.DecodeUTF8(record[(newline + 1)..]);
            if (key is null)
            {
                if (strict)
                {
                    throw new GitOperationError(GitOperationErrorKind.UnreadablePath, RepoPath.Escaped(record[..newline]));
                }

                continue;
            }

            if (value is null || key.Length <= section.Length + suffix.Length)
            {
                continue;
            }

            entries.Add((key[section.Length..^suffix.Length], value));
        }

        return entries;
    }

    /// <summary>
    /// Refuses with <see cref="SubmoduleOperationErrorKind.InvalidURL"/> (the value
    /// <see cref="DisplayText.Sanitize"/>d: it comes from the repo) the first of <paramref name="urls"/> (the
    /// <c>.gitmodules</c> URLs, every value of each name) of one of <paramref name="names"/> that
    /// <see cref="RequireStoredUrl"/> refuses, before git copies it into a config or fetches from it.
    /// </summary>
    private static void RequireGitmodulesUrls(
        List<(string Name, string Value)> urls, IReadOnlyCollection<string> names)
    {
        foreach (var (name, url) in urls)
        {
            if (!names.Contains(name))
            {
                continue;
            }

            RequireStoredUrl(url, gitmodules: true);
        }
    }

    /// <summary>
    /// Right before git clones or fetches: refuses (<see cref="SubmoduleOperationErrorKind.InvalidURL"/>) the first value
    /// of <c>git config -z</c> + <paramref name="lookup"/> in this repo (<paramref name="keyed"/>: <c>--get-regexp</c>
    /// records, key then value) that <see cref="RequireStoredUrl"/> refuses or that is not valid UTF-8 (escaped).
    /// </summary>
    private async Task RequireStoredUrlsAsync(string[] lookup, bool keyed)
    {
        var output = (await ExecAsync(["config", "-z", .. lookup], allowedExitCodes: [0, 1]).ConfigureAwait(false)).Stdout;
        // `<value>\0`, or `<key>\n<value>\0`, per entry.
        foreach (var memory in GitInvocation.SplitOnNul(output))
        {
            var record = memory.Span;
            if (keyed)
            {
                var newline = record.IndexOf((byte)'\n');
                if (newline < 0)
                {
                    continue;
                }

                record = record[(newline + 1)..];
            }

            RequireStoredUrl(
                GitInvocation.DecodeUTF8(record)
                ?? throw new SubmoduleOperationError(SubmoduleOperationErrorKind.InvalidURL, RepoPath.Escaped(record)),
                gitmodules: false);
        }
    }

    /// <summary>
    /// A URL the repo provides (<paramref name="gitmodules"/>: a <c>.gitmodules</c> value; else a URL git already
    /// resolved into a config: a <c>submodule.&lt;name&gt;.url</c>, which <c>init</c> resolves against this repo's
    /// remote, or a submodule's remote): refused (<see cref="SubmoduleOperationErrorKind.InvalidURL"/>, the value
    /// <see cref="DisplayText.Sanitize"/>d) when git could run it or read it as an option: a leading <c>-</c>, a control
    /// character, <c>&lt;transport&gt;::</c>, or a <c>scheme://</c> or scp-like authority or host that starts with
    /// <c>-</c>. On Windows also, by <see cref="WindowsLocalUrl"/>, a host form (UNC, <c>\\?\</c>, <c>\\.\</c>,
    /// <c>\??\</c>, <c>file://host/share</c>, also after leading spaces: git would open it on another machine) at both checks, and a drive form (<c>C:/x</c>,
    /// <c>file:///C:/x</c>) at the <c>.gitmodules</c> one only: git writes a relative URL of a local superproject into
    /// the config as a drive path, which still goes to git's protocol policy. Any other local path, <c>file://</c>,
    /// <c>http://</c> and <c>git://</c> are left to that policy, as on the Mac (git refuses a submodule's file
    /// transport unless the user's config allows it).
    /// </summary>
    private static void RequireStoredUrl(string url, bool gitmodules)
    {
        var scheme = url.IndexOf("://", StringComparison.Ordinal);
        var colon = url.IndexOf(':', StringComparison.Ordinal);
        // As git splits it: scp-like when no `/` comes before the first colon.
        var authority = scheme >= 0 ? url[(scheme + 3)..].Split('/')[0]
            : colon > 0 && !url[..colon].Contains('/', StringComparison.Ordinal) ? url[..colon]
            : "";
        if (url.StartsWith('-') || HasControlCharacter(url) || TransportPrefix().IsMatch(url)
            || authority.StartsWith('-') || authority.Split('@')[^1].TrimStart('[').StartsWith('-')
            || (OperatingSystem.IsWindows() && IsRefusedWindowsLocalUrl(url, gitmodules)))
        {
            throw new SubmoduleOperationError(SubmoduleOperationErrorKind.InvalidURL, DisplayText.Sanitize(url));
        }
    }

    /// <summary>The Windows path forms of a stored URL (<see cref="WindowsLocalUrl"/>).</summary>
    internal enum WindowsLocalUrlForm
    {
        /// <summary>Neither: a relative <c>./</c> or <c>../</c> URL, https, ssh, scp-like, a POSIX path.</summary>
        Other,

        /// <summary>A drive path: <c>C:\x</c>, <c>C:/x</c>, <c>C:x</c>, <c>/C:/x</c>, <c>file:///C:/x</c>.</summary>
        Drive,

        /// <summary>A path on another machine or a device: <c>\\host\share</c>, <c>//host/share</c>, <c>\\?\</c>,
        /// <c>\\.\</c>, <c>\??\UNC\host\share</c>, <c>file://host/share</c>, <c>file:////host/share</c>.</summary>
        Host,
    }

    /// <summary>
    /// The Windows path form of <paramref name="url"/>, by rule, not by list (pure string work, so it runs on any OS):
    /// leading spaces and tabs are trimmed (so they hide no form), a leading <c>file:</c> (any case, those 5 characters
    /// only) is dropped (spaces and tabs after it are trimmed too), then the rest is a <see cref="WindowsLocalUrlForm.Host"/> when it starts with one separator
    /// (<c>\</c> or <c>/</c>), <c>??</c> and a separator (the NT object namespace <c>\??\</c>, which Win32 passes
    /// through, so <c>\??\UNC\host\share</c> reaches another machine; <c>\??\C:\x</c> too, the safe side); else a
    /// <see cref="WindowsLocalUrlForm.Drive"/> when it starts with an ASCII letter and <c>:</c>, or with one to three
    /// separators then those; otherwise a <see cref="WindowsLocalUrlForm.Host"/> when it starts with two separators of
    /// either kind (<c>\\</c>, <c>//</c>, <c>\/</c>, <c>/\</c>).
    /// </summary>
    internal static WindowsLocalUrlForm WindowsLocalUrl(string url)
    {
        var trimmed = url.TrimStart(' ', '\t');
        var rest = trimmed.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
            ? trimmed[5..].TrimStart(' ', '\t')
            : trimmed;
        if (rest.Length >= 4 && rest[0] is '\\' or '/' && rest[1] == '?' && rest[2] == '?' && rest[3] is '\\' or '/')
        {
            return WindowsLocalUrlForm.Host;
        }

        var separators = 0;
        while (separators < rest.Length && rest[separators] is '\\' or '/')
        {
            separators++;
        }

        if (separators <= 3 && rest.Length > separators + 1 && char.IsAsciiLetter(rest[separators])
            && rest[separators + 1] == ':')
        {
            return WindowsLocalUrlForm.Drive;
        }

        return separators >= 2 ? WindowsLocalUrlForm.Host : WindowsLocalUrlForm.Other;
    }

    /// <summary>Whether <see cref="RequireStoredUrl"/> refuses <paramref name="url"/> on Windows for its form: a host
    /// form at both checks, a drive form at the <paramref name="gitmodules"/> one only.</summary>
    internal static bool IsRefusedWindowsLocalUrl(string url, bool gitmodules) => WindowsLocalUrl(url) switch
    {
        WindowsLocalUrlForm.Host => true,
        WindowsLocalUrlForm.Drive => gitmodules,
        _ => false,
    };

    /// <summary>The <c>.gitmodules</c> names by path (a path given twice is left out).</summary>
    private async Task<Dictionary<string, string>> SubmoduleNamesAsync()
    {
        var names = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (name, path) in await GitmodulesValuesAsync("path", strict: false).ConfigureAwait(false))
        {
            if (!names.TryGetValue(path, out var list))
            {
                list = [];
                names[path] = list;
            }

            list.Add(name);
        }

        return names.Where(pair => pair.Value.Count == 1)
            .ToDictionary(pair => pair.Key, pair => pair.Value[0], StringComparer.Ordinal);
    }

    /// <summary>One submodule of a level: its <c>.gitmodules</c> name, its path and the commit the index records.</summary>
    private sealed record SubmoduleEntry(string Name, string Path, string Commit);

    /// <summary>
    /// The submodules of this level: <c>.gitmodules</c> entries (with a valid path) whose path has a gitlink at stage 0
    /// in the index, in index order, with the recorded commit. A path that is not valid UTF-8 is left out.
    /// </summary>
    private async Task<List<SubmoduleEntry>> SubmoduleEntriesAsync()
    {
        var names = (await SubmoduleNamesAsync().ConfigureAwait(false))
            .Where(pair => IsSubmodulePath(pair.Key))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        var entries = new List<SubmoduleEntry>();
        if (names.Count == 0)
        {
            return entries;
        }

        var output = (await ExecAsync(
            ["--literal-pathspecs", "ls-files", "-s", "-z", "--", .. names.Keys.Order(StringComparer.Ordinal)])
            .ConfigureAwait(false)).Stdout;
        // `<mode> <sha> <stage>\t<path>` per entry.
        foreach (var memory in GitInvocation.SplitOnNul(output))
        {
            var record = memory.Span;
            var tab = record.IndexOf((byte)'\t');
            if (tab < 0)
            {
                continue;
            }

            var fields = Encoding.ASCII.GetString(record[..tab]).Split(' ');
            // A conflicted gitlink (stages 1 to 3) is left out, as a discard leaves it.
            if (fields.Length != 3 || fields[0] != "160000" || fields[2] != "0" || !IsObjectID(fields[1])
                || GitInvocation.DecodeUTF8(record[(tab + 1)..]) is not { } path
                || !names.TryGetValue(path, out var name)
                || entries.Any(entry => string.Equals(entry.Path, path, StringComparison.Ordinal)))
            {
                continue;
            }

            entries.Add(new SubmoduleEntry(name, path, fields[1]));
        }

        return entries;
    }

    /// <summary><c>.gitmodules</c> at the worktree root, a regular file (not followed through a link).</summary>
    private static bool HasGitmodules(string cwd) =>
        RepoPath.Lstat(Path.Combine(cwd, ".gitmodules")) == RepoPath.EntryKind.File;

    /// <summary>The rules of <see cref="ValidateSubmodulePath"/>.</summary>
    private static bool IsSubmodulePath(string path) =>
        path.Length > 0 && !path.StartsWith('-') && !path.StartsWith('/') && !HasControlCharacter(path)
        && path.Split('/').All(part => part.Length > 0 && part is not ("." or "..")
            && !string.Equals(part, ".git", StringComparison.OrdinalIgnoreCase))
        && RepoPath.IsSafe(path);

    /// <summary>A Unicode control or format character (categories Cc and Cf, as Foundation's
    /// <c>controlCharacters</c>).</summary>
    private static bool HasControlCharacter(string text) =>
        text.EnumerateRunes().Any(rune => Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format);

    /// <summary>
    /// Deletes the git folder <paramref name="folder"/> (already checked: no link on its way), if it is there (a file
    /// there is left alone). The folder itself a link, or an entry that cannot be read, and a folder
    /// link anywhere below it are refused right here (<see cref="GitOperationErrorKind.PathInsideLink"/>, the link's full
    /// path; <see cref="RepoPath.FirstLinkIn"/>, strict), nothing deleted: remove's <c>deinit</c> and <c>git rm</c> ran
    /// since its first check. Git writes its object and pack files read-only, which Windows refuses to delete, so those
    /// are made writable first, by a walk that never enters a link (a folder link met there is refused too; a file link
    /// is left as is).
    /// </summary>
    private static void DeleteGitFolder(string folder)
    {
        switch (RepoPath.Lstat(folder))
        {
            case RepoPath.EntryKind.Missing or RepoPath.EntryKind.File:
                return;
            case RepoPath.EntryKind.Link or RepoPath.EntryKind.Other:
                throw new GitOperationError(GitOperationErrorKind.PathInsideLink, folder);
        }

        if (RepoPath.FirstLinkIn(folder) is { } link)
        {
            throw new GitOperationError(GitOperationErrorKind.PathInsideLink, link);
        }

        if (OperatingSystem.IsWindows())
        {
            var options = new EnumerationOptions
            {
                AttributesToSkip = 0,
                IgnoreInaccessible = false,
                RecurseSubdirectories = false,
                ReturnSpecialDirectories = false,
            };
            var pending = new Stack<string>([folder]);
            while (pending.TryPop(out var current))
            {
                foreach (var entry in new DirectoryInfo(current).EnumerateFileSystemInfos("*", options))
                {
                    if (entry.Attributes.HasFlag(FileAttributes.Directory))
                    {
                        switch (RepoPath.Lstat(entry.FullName))
                        {
                            case RepoPath.EntryKind.Directory:
                                pending.Push(entry.FullName);
                                break;
                            case RepoPath.EntryKind.Link or RepoPath.EntryKind.Other:
                                throw new GitOperationError(GitOperationErrorKind.PathInsideLink, entry.FullName);
                        }
                    }
                    else if (entry.Attributes.HasFlag(FileAttributes.ReadOnly)
                             && !entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    {
                        entry.Attributes &= ~FileAttributes.ReadOnly;
                    }
                }
            }
        }

        Directory.Delete(folder, recursive: true);
    }

    /// <summary>One path's failure for <see cref="SubmoduleUpdateFailure"/>: git's own words when git failed.</summary>
    private static string Message(Exception error) => error switch
    {
        GitError git => string.IsNullOrEmpty(git.StderrTail) ? "git failed." : git.StderrTail,
        NetworkTokenWithheld withheld => Message(withheld.Error),
        _ => error.Message,
    };

    /// <summary><c>&lt;transport&gt;::</c> at the start of a URL (git's remote-helper syntax).</summary>
    [GeneratedRegex(@"\A[A-Za-z0-9+.\-]*::")]
    private static partial Regex TransportPrefix();
}
