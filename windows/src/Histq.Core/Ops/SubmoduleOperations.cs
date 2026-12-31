// Submodule writes: update (level by level), auto-update after a write, the submodule step of a clone, sync, add,
// remove, set URL and set branch, and the checks of a typed URL and path. All are ops of the Rust core ("Submodules"
// under OPERATIONS in histq_core.h; core/histq-core/src/ops/submodules.rs). Each public operation takes the runner's
// write lane exactly once. Nothing is journaled: the undo journal skips gitlinks.
//
// Safety: what `.gitmodules` says comes with the repository, so the core refuses a name, path or URL of it that git could
// misuse before git sees it, asks the token gate for each submodule right before the git that fetches it, and refuses a
// submodule behind a link or with one in it (Git for Windows takes a junction for a plain folder). The rules are those of
// the computer it runs on, also where the tests run on the Mac: only Windows refuses a drive or host form of a URL.
//
// The Swift side is SubmoduleOperations.swift.
using System.Text.Json;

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
        // Also without an account: the core reads each submodule with this base.
        var credential = (Credential ?? new NetworkCredential(null, @base, [])) with { Base = @base };
        try
        {
            return await WriteOpAsync(
                "submodule.auto_update",
                new()
                {
                    ["before"] = before,
                    ["network"] = GitInvocation.Network(NetworkEnv, credential, NetworkTimeout, hooksFolder: null),
                    ["rules"] = SubmoduleRules,
                },
                AutoUpdate, ct).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return new SubmoduleAutoUpdate(failed: [new SubmoduleUpdateFailure.Failure("", error.Message)]);
        }
    }

    /// <summary>
    /// Updates the submodules at <paramref name="paths"/> (empty = every submodule of the repo) to the commit the index
    /// records, in one lane: <paramref name="initialize"/> runs <c>git submodule init</c> first,
    /// <paramref name="recursive"/> then does the same for every submodule of each updated one, level by level. Returns
    /// the submodules skipped for their update mode; throws <see cref="SubmoduleUpdateFailure"/> when some failed (the
    /// others are still updated; a URL that git could run, read as an option or, on Windows, take for a host or a drive
    /// is one, git not run for it), <see cref="SubmoduleOperationError"/> for a path that fails
    /// <see cref="ValidateSubmodulePath"/>, and <see cref="GitOperationError"/> (<see cref="GitOperationErrorKind.PathInsideLink"/>)
    /// when a submodule's folder is below a link, is one or holds one: the update stops there. Each submodule has
    /// <see cref="NetworkTimeout"/> for itself.
    /// </summary>
    public Task<IReadOnlyList<SkippedSubmodule>> UpdateSubmodulesAsync(
        IReadOnlyList<string> paths, bool initialize, bool recursive, CancellationToken ct = default) =>
        WriteOpAsync("submodule.update", UpdateRequest(paths, initialize, recursive, restoring: false), SkippedOf, ct);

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
    /// <c>git submodule sync</c> of <paramref name="paths"/> (empty = every submodule), then of those in them, level by
    /// level, in one lane: the URLs of <c>.gitmodules</c> copied into the repo's config and each submodule's remote. It
    /// fetches nothing. Each level is checked before git copies anything there, so a refusal leaves only the levels above
    /// it synced. Refused: a path that is not exactly the one of a <c>.gitmodules</c> entry
    /// (<see cref="SubmoduleOperationErrorKind.NotASubmodule"/>), a submodule whose folder is below a link, is one or
    /// holds one (<see cref="GitOperationErrorKind.PathInsideLink"/>), and a URL that an update would not use either
    /// (<see cref="SubmoduleOperationErrorKind.InvalidURL"/>). Without a <c>.gitmodules</c> file in the worktree (a link
    /// is none) it does nothing and runs no git.
    /// </summary>
    public Task SyncSubmodulesAsync(IReadOnlyList<string> paths, CancellationToken ct = default) =>
        WriteOpAsync(
            "submodule.sync", new() { ["paths"] = SubmodulePaths(paths), ["rules"] = SubmoduleRules }, ct);

    /// <summary>
    /// Adds the repository at <paramref name="url"/> as a submodule at <paramref name="path"/> (staged), on
    /// <paramref name="branch"/> (null or empty = the remote's default), with its own submodules when
    /// <paramref name="recursive"/>, in one lane; it is left detached at its recorded commit, as an update leaves it. The
    /// clone runs without the token: <c>submodule add</c> also stages <c>.gitmodules</c> and the gitlink in this repo,
    /// which runs this repo's own clean filters (the user's own helpers still answer). Refused before git runs when the
    /// path's folder is below a link, is one or holds one (<see cref="GitOperationErrorKind.PathInsideLink"/>), or its
    /// <c>modules/&lt;path&gt;</c> folder has a link on its way (<see cref="SubmoduleOperationErrorKind.InvalidName"/>);
    /// a refusal of the update that follows the add leaves the submodule added and staged. Throws
    /// <see cref="SubmoduleUpdateFailure"/> when only the update of its own submodules failed.
    /// </summary>
    public Task AddSubmoduleAsync(
        string url, string path, string? branch, bool recursive, CancellationToken ct = default) =>
        WriteOpAsync(
            "submodule.add",
            OnRemote(new()
            {
                ["url"] = url,
                ["path"] = SubmodulePaths([path])[0],
                ["branch"] = string.IsNullOrEmpty(branch) ? null : branch,
                ["recursive"] = recursive,
                ["rules"] = SubmoduleRules,
            }), ct);

    /// <summary>
    /// Removes the submodule at <paramref name="path"/> completely, in one lane: <c>deinit</c>, <c>git rm</c> (the
    /// removal stays staged: gitlink and <c>.gitmodules</c> entry) and its <c>modules/&lt;name&gt;</c> git folder.
    /// Without <paramref name="force"/>, local changes in the submodule make git refuse (thrown, nothing removed).
    /// Refused before git runs, also with <paramref name="force"/>, when the path is no submodule
    /// (<see cref="SubmoduleOperationErrorKind.NotASubmodule"/>), its name is not safe or its git folder could be that
    /// of another submodule (<see cref="SubmoduleOperationErrorKind.InvalidName"/>), or its folder or its
    /// <c>modules/&lt;name&gt;</c> folder is below a link, is one or holds one
    /// (<see cref="GitOperationErrorKind.PathInsideLink"/>; a link on the way to the git folder:
    /// <see cref="SubmoduleOperationErrorKind.InvalidName"/>); both are checked again right before each is deleted, a
    /// refusal then leaving what ran so far.
    /// </summary>
    public Task RemoveSubmoduleAsync(string path, bool force, CancellationToken ct = default) =>
        WriteOpAsync(
            "submodule.remove",
            new() { ["path"] = SubmodulePaths([path])[0], ["force"] = force, ["rules"] = SubmoduleRules }, ct);

    /// <summary>
    /// Sets the URL of the submodule at <paramref name="path"/> in <c>.gitmodules</c>, in one lane; git syncs it into the
    /// repo's config and the submodule's remote itself, so a link is refused as <see cref="SyncSubmodulesAsync"/>
    /// refuses it.
    /// </summary>
    public Task SetSubmoduleUrlAsync(string path, string url, CancellationToken ct = default) =>
        WriteOpAsync(
            "submodule.set_url",
            new() { ["path"] = SubmodulePaths([path])[0], ["url"] = url, ["rules"] = SubmoduleRules }, ct);

    /// <summary>Sets the branch of the submodule at <paramref name="path"/> in <c>.gitmodules</c>, in one lane; an empty
    /// <paramref name="branch"/> removes it (the remote's default).</summary>
    public Task SetSubmoduleBranchAsync(string path, string branch, CancellationToken ct = default) =>
        WriteOpAsync(
            "submodule.set_branch",
            new()
            {
                ["path"] = SubmodulePaths([path])[0],
                ["branch"] = branch.Length == 0 ? null : branch,
                ["rules"] = SubmoduleRules,
            }, ct);

    // Validation.

    /// <summary>
    /// A typed submodule URL (add, set URL): <c>https://</c>, <c>ssh://</c>, scp-like <c>[user@]host:path</c>, or
    /// relative <c>./</c> <c>../</c> (resolved against this repo's remote), and nothing that git or ssh would run or read
    /// as an option; on Windows also no drive path (<c>C:/x</c>, <c>C:x</c>: git takes a one-letter host for a drive) and
    /// no <c>\</c> that git could take for a separator of the host. Else
    /// <see cref="SubmoduleOperationErrorKind.InvalidURL"/>. Runs no git.
    /// </summary>
    public static void ValidateSubmoduleUrl(string url)
    {
        if (!IsValid("ops.check_url", new { kind = "submodule", url, rules = RepoPath.Rules(PathFlavor.Host) }))
        {
            throw new SubmoduleOperationError(SubmoduleOperationErrorKind.InvalidURL, url);
        }
    }

    /// <summary>
    /// A submodule path, relative to the top of the repo: not empty, no leading <c>-</c>, no control characters, not
    /// absolute, and no empty, <c>.</c>, <c>..</c> or <c>.git</c> (in any case) component; and
    /// <see cref="RepoPath.IsSafe"/> by the host's rules (on Windows also no <c>\</c>, colon, reserved device name,
    /// NTFS-forbidden character or trailing dot or space). Else <see cref="SubmoduleOperationErrorKind.InvalidPath"/>.
    /// Runs no git.
    /// </summary>
    public static void ValidateSubmodulePath(string path)
    {
        SubmodulePaths([path]);
        if (!IsValid("ops.check_path", new { kind = "submodule", path, rules = RepoPath.Rules(PathFlavor.Host) }))
        {
            throw new SubmoduleOperationError(SubmoduleOperationErrorKind.InvalidPath, path);
        }
    }

    private static bool IsValid<T>(string check, T typed) =>
        NativeCore.Call(CoreMessage.Request(check, typed), reply => reply.Decode<CheckedName>()).Valid;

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
    /// <see cref="UpdateSubmodulesAsync"/> for a discard, inside the caller's lane: it takes none itself, and gives the
    /// failures back. <paramref name="prefix"/> goes before each path of the result. <paramref name="restoring"/>: the
    /// configured update mode is not skipped, and a submodule that is not initialized but checked out away from its
    /// recorded commit is a failure, not left alone. A refusal (<see cref="GitOperationError"/>) is thrown.
    /// </summary>
    internal async Task<SubmoduleUpdateFailure> UpdateLevelAsync(
        IReadOnlyList<string> paths, bool initialize, bool recursive, string prefix, bool restoring = false)
    {
        SubmoduleUpdateFailure report;
        try
        {
            report = new([], await RunOpAsync(
                "submodule.update", UpdateRequest(paths, initialize, recursive, restoring), SkippedOf, writes: true)
                .ConfigureAwait(false));
        }
        catch (SubmoduleUpdateFailure failure)
        {
            report = failure;
        }

        return new SubmoduleUpdateFailure(
            [.. report.Failures.Select(entry => entry with { Path = prefix + entry.Path })],
            [.. report.Skipped.Select(entry => entry with { Path = prefix + entry.Path })]);
    }

    private Dictionary<string, object?> UpdateRequest(
        IReadOnlyList<string> paths, bool initialize, bool recursive, bool restoring) => OnRemote(new()
    {
        ["paths"] = SubmodulePaths(paths),
        ["initialize"] = initialize,
        ["recursive"] = recursive,
        ["restoring"] = restoring,
        ["rules"] = SubmoduleRules,
    });

    /// <summary>Those of this computer, also where the tests run on the Mac: a <c>file://</c> or drive URL is refused only
    /// on Windows.</summary>
    private static readonly object SubmoduleRules = RulesFor(PathFlavor.Host);

    /// <summary><paramref name="paths"/>, for a request: JSON would turn half a character into another one, and so name
    /// another submodule. The core checks the rest.</summary>
    private static IReadOnlyList<string> SubmodulePaths(IReadOnlyList<string> paths) =>
        paths.FirstOrDefault(path => !RepoPath.IsText(path)) is { } path
            ? throw new SubmoduleOperationError(SubmoduleOperationErrorKind.InvalidPath, path)
            : paths;

    /// <summary><c>.gitmodules</c> at the worktree root, a regular file (not followed through a link).</summary>
    private static bool HasGitmodules(string cwd) =>
        RepoPath.Lstat(Path.Combine(cwd, ".gitmodules")) == RepoPath.EntryKind.File;

    // The replies: "Submodules" in histq_core.h.

    private static IReadOnlyList<SkippedSubmodule> SkippedOf(CoreView reply) => reply.Decode<UpdateReply>().Skipped;

    private sealed record UpdateReply(IReadOnlyList<SkippedSubmodule> Skipped);

    private static SubmoduleAutoUpdate AutoUpdate(CoreView view)
    {
        var reply = view.Decode<AutoUpdateReply>();
        return new SubmoduleAutoUpdate(
            reply.Updated,
            [.. reply.Skipped.Select(skipped => new SubmoduleAutoUpdate.Skip(skipped.Path, skipped.Reason switch
            {
                "not_recorded_before" => new SubmoduleAutoUpdate.Reason.NotRecordedBefore(),
                "update_mode" => new SubmoduleAutoUpdate.Reason.UpdateMode(skipped.Mode!),
                "moved" => new SubmoduleAutoUpdate.Reason.Moved(),
                "on_branch" => new SubmoduleAutoUpdate.Reason.OnBranch(skipped.Branch!),
                "dirty" => new SubmoduleAutoUpdate.Reason.Dirty(),
                var reason => throw new JsonException($"unknown reason: {reason}"),
            }))],
            reply.Failed);
    }

    private sealed record AutoUpdateReply(
        IReadOnlyList<string> Updated, IReadOnlyList<SkippedReply> Skipped,
        IReadOnlyList<SubmoduleUpdateFailure.Failure> Failed);

    private sealed record SkippedReply(string Path, string Reason, string? Mode, string? Branch);
}
