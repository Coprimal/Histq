// The user-initiated writes of a worktree: commit, amend, edit HEAD's message, stage, unstage, discard, remove
// untracked files, ignore, and undo and redo (checkout, branches and tags are in GitOperations.Refs.cs, the stash
// operations in GitOperations.Stash.cs, merge, rebase, cherry-pick, revert, reset and continue/abort/skip in
// GitOperations.History.cs). Each public operation takes the runner's write lane
// (GitRunner.MutateAsync) exactly once; a lane body only calls ExecAsync, never another public operation or
// PatchBuilder.ApplyAsync (a nested MutateAsync deadlocks), so hunk and line apply are called by the session directly.
// As every write, a lane command has no timeout and is never killed: the token only cancels a write still waiting in
// the lane, and a write that meets another git's index.lock fails with GitErrorKind.IndexLock (never deleted here).
// Network commands alone (NetworkExecAsync) stop after the network timeout.
//
// Safety: a user string never becomes an option. Paths go after `--` with `--literal-pathspecs` (no pathspec magic),
// revisions after `--end-of-options` or as checked object ids, messages through stdin; a new branch or tag name is
// checked (no leading `-`, `git check-ref-format`); a path below a folder link (a junction, which Git for Windows takes
// for a plain folder) is refused, so git never deletes or overwrites a file outside the worktree. Messages, titles
// and reflog subjects stay raw here: only the UI sanitizes them for display.
//
// Undo: with a journal, every operation here but ignore is snapshotted before and after inside its own lane, so no
// other write can slip in between; UndoAsync and RedoAsync move between those snapshots.
//
// Ported from GitOperations.swift at fa39b0c (commit 244-250, amend 251-265, editHeadMessage 266-291, stage and
// unstage 292-318, discard 324-385, ignore 1052-1131, stashTop/autostashPending 1489-1554, undo and redo 1623-1637,
// validation 1639-1690, signing 1718-1734, journaled 1760-1802, subject 1814, lane/exec 1831-1852), and from
// GitOperations.swift at 52c12c9 the stash journaling (stashPush 1398-1406, stash(verb) 1452-1469) and journaled's
// before/after contract (1753-1802, shortRevision 1820-1823), and the error cases invalidMainline,
// noOperationInProgress and rebaseWouldConflict (36-51; messages from RepoSession.swift 6923-6935).
//
// Token: ported from GitOperations.swift at 24127bc (NetworkTokenWithheld 59-79, RemoteFetchFailure 81-103,
// NetworkCredential and init 150-204, network exec 1977-2059). With a credential, each network command asks
// GitInvocation.NetworkTokenAsync first (per call, for the remotes it contacts) and gets the tokens of the hosts it
// reaches only when the gate lets it; see NetworkExecAsync. The fetch family is in GitOperations.Network.cs, the push
// family in GitOperations.Push.cs, pull, pullBranch, fetchRefspec, pruneRemoteBranchIfDeleted and pullRequestFiles in
// GitOperations.Pull.cs, the remotes in GitOperations.Remotes.cs and the worktrees in GitOperations.Worktrees.cs; their
// error cases are all here (GitOperationErrorKind, the M6 cases ported from GitOperations.swift at 888c259 23-59 with
// their messages from RepoSession.swift 7161-7192).
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Histq.Core;

/// <summary>The cases of <see cref="GitOperationError"/>.</summary>
public enum GitOperationErrorKind
{
    InvalidBranchName,
    InvalidTagName,

    /// <summary>A remote name that starts with <c>-</c> or that <c>git remote</c> does not list.</summary>
    InvalidRemoteName,

    /// <summary>An object id that is not 4 to 64 hex digits.</summary>
    InvalidObjectID,

    /// <summary>A path operation got no paths (<c>reset --</c> or <c>clean --</c> without paths would touch everything).</summary>
    NoPaths,

    /// <summary>A path git could read or write outside the worktree through (<see cref="RepoPath.IsBelowLink"/>): below
    /// a folder that is a link (a symlink, a junction, a mount point), or not a plain path (<c>..</c>, an empty
    /// component, a drive), or itself a folder link (or holding one) where a write replaces it.
    /// <see cref="GitOperationError.Value"/> is the path.</summary>
    PathInsideLink,

    /// <summary>Something the operation does not take (<see cref="GitOperationError.Value"/> names it).</summary>
    Unsupported,

    /// <summary>A stash hash <c>git stash list</c> no longer has (dropped or popped meanwhile).
    /// <see cref="GitOperationError.Value"/> is the hash.</summary>
    StashNotFound,

    /// <summary>A cherry-pick or revert parent below 1. <see cref="GitOperationError.Value"/> is the number.</summary>
    InvalidMainline,

    /// <summary>Continue, abort or skip asked with no operation in progress.</summary>
    NoOperationInProgress,

    /// <summary>A rebase with stashed local changes was rolled back: a commit did not replay cleanly
    /// (<see cref="GitOperationError.LocalChanges"/> false) or the changes did not apply cleanly to the rebased branch
    /// (true). <see cref="GitOperationError.Paths"/> are the conflicted files.</summary>
    RebaseWouldConflict,

    /// <summary>HEAD is no longer what the operation was asked for (a reset whose branch was checked out of meanwhile).
    /// <see cref="GitOperationError.Value"/> is the HEAD expected (a full ref name, or <c>HEAD</c> for a detached
    /// one).</summary>
    HeadMoved,

    /// <summary>A remote URL or path that is empty, starts with <c>-</c> or holds a control character.
    /// <see cref="GitOperationError.Value"/> is the URL.</summary>
    InvalidRemoteURL,

    /// <summary>A <c>fetchRefspec</c> refspec that is not <c>&lt;remote ref&gt;:&lt;new local branch&gt;</c> (a force
    /// <c>+</c>, an option, a pattern). <see cref="GitOperationError.Value"/> is the refspec.</summary>
    InvalidRefspec,

    /// <summary>A new worktree's folder that is relative, has <c>..</c>, control characters, a missing parent or already
    /// exists. <see cref="GitOperationError.Value"/> is the path.</summary>
    InvalidWorktreePath,

    /// <summary>A path <c>git worktree list</c> does not have. <see cref="GitOperationError.Value"/> is the path.</summary>
    NotAWorktree,

    /// <summary>The main worktree cannot be removed. <see cref="GitOperationError.Value"/> is its path.</summary>
    MainWorktree,

    /// <summary>The worktree the operations run in (removing it deletes the caller's folder).
    /// <see cref="GitOperationError.Value"/> is its path.</summary>
    CurrentWorktree,

    /// <summary>A pull of a branch that is not checked out stopped on conflicts before changing it:
    /// <see cref="GitOperationError.Value"/> is the branch, <see cref="GitOperationError.Paths"/> the conflicted files
    /// (empty when git does not name them, as for a rebase).</summary>
    PullWouldConflict,

    /// <summary>A pull of a branch that is not checked out cannot merge or rebase it without a checkout, for
    /// <see cref="GitOperationError.Reason"/>; <see cref="GitOperationError.Value"/> is the branch, which was not
    /// changed.</summary>
    PullNeedsCheckout,

    /// <summary>The repository's git folder is on a network share (its <c>.git</c> file names a UNC path) while its files
    /// are local, so the git-folder files an operation would read or put back (a commit's auto-stash, a stopped
    /// sequence's or rebase's state, FETCH_HEAD) cannot be checked. Windows only: no Mac counterpart.</summary>
    GitDirOnShare,

    /// <summary>A path git listed (or a patch names) that is not valid UTF-8: Git for Windows writes such a name under
    /// another name than a lossy decode gives, so no link guard can check it (<see cref="RepoPath.DecodeListed"/>).
    /// <see cref="GitOperationError.Value"/> is the path as git quotes it (<c>x\206/y</c>). Windows only: no Mac
    /// counterpart.</summary>
    UnreadablePath,
}

/// <summary>A write refused before git ran. Equal when the kind, value, paths and local-changes flag are equal.</summary>
public sealed class GitOperationError : Exception, IEquatable<GitOperationError>
{
    public GitOperationError(GitOperationErrorKind kind, string value = "")
        : this(kind, value, [], false)
    {
    }

    private GitOperationError(
        GitOperationErrorKind kind, string value, IReadOnlyList<string> paths, bool localChanges, string reason = "")
        : base(MessageFor(kind, value, paths, localChanges, reason))
    {
        Kind = kind;
        Value = value;
        Paths = paths;
        LocalChanges = localChanges;
        Reason = reason;
    }

    public GitOperationErrorKind Kind { get; }

    /// <summary>The refused name, id or thing, raw (sanitize it for display).</summary>
    public string Value { get; }

    /// <summary><see cref="GitOperationErrorKind.RebaseWouldConflict"/> and
    /// <see cref="GitOperationErrorKind.PullWouldConflict"/>: the conflicted files, top-level relative, raw; empty for
    /// the other kinds.</summary>
    public IReadOnlyList<string> Paths { get; }

    /// <summary><see cref="GitOperationErrorKind.RebaseWouldConflict"/>: the local changes, not a commit, would
    /// conflict.</summary>
    public bool LocalChanges { get; }

    /// <summary><see cref="GitOperationErrorKind.PullNeedsCheckout"/>: why the branch needs a checkout, raw; empty for
    /// the other kinds.</summary>
    public string Reason { get; }

    /// <summary>A rebase with stashed local changes that was rolled back (<see cref="GitOperationErrorKind.RebaseWouldConflict"/>).</summary>
    public static GitOperationError RebaseWouldConflict(IReadOnlyList<string> paths, bool localChanges) =>
        new(GitOperationErrorKind.RebaseWouldConflict, "", paths, localChanges);

    /// <summary>A pull of <paramref name="branch"/> (not checked out) that would stop on conflicts in
    /// <paramref name="paths"/> (<see cref="GitOperationErrorKind.PullWouldConflict"/>).</summary>
    public static GitOperationError PullWouldConflict(string branch, IReadOnlyList<string> paths) =>
        new(GitOperationErrorKind.PullWouldConflict, branch, paths, false);

    /// <summary>A pull of <paramref name="branch"/> (not checked out) that needs a checkout for
    /// <paramref name="reason"/> (<see cref="GitOperationErrorKind.PullNeedsCheckout"/>).</summary>
    public static GitOperationError PullNeedsCheckout(string branch, string reason) =>
        new(GitOperationErrorKind.PullNeedsCheckout, branch, [], false, reason);

    public bool Equals(GitOperationError? other) =>
        other is not null && Kind == other.Kind && string.Equals(Value, other.Value, StringComparison.Ordinal)
        && LocalChanges == other.LocalChanges && Paths.SequenceEqual(other.Paths, StringComparer.Ordinal)
        && string.Equals(Reason, other.Reason, StringComparison.Ordinal);

    public override bool Equals(object? obj) => Equals(obj as GitOperationError);

    public override int GetHashCode() =>
        HashCode.Combine(Kind, StringComparer.Ordinal.GetHashCode(Value), LocalChanges, Paths.Count,
            StringComparer.Ordinal.GetHashCode(Reason));

    private static string MessageFor(
        GitOperationErrorKind kind, string value, IReadOnlyList<string> paths, bool localChanges, string reason) => kind switch
    {
        GitOperationErrorKind.InvalidBranchName => $"\"{value}\" is not a valid branch name.",
        GitOperationErrorKind.InvalidTagName => $"\"{value}\" is not a valid tag name.",
        GitOperationErrorKind.InvalidRemoteName => $"\"{value}\" is not a valid remote name.",
        GitOperationErrorKind.InvalidObjectID => $"\"{value}\" is not a commit id.",
        GitOperationErrorKind.NoPaths => "No files were given.",
        GitOperationErrorKind.PathInsideLink =>
            $"\"{value}\" could lead outside the repository (through a link to another folder, such as a symbolic link or junction, or through \"..\"), so Histq does not change it.",
        GitOperationErrorKind.StashNotFound => "That stash no longer exists.",
        GitOperationErrorKind.InvalidMainline => $"A merge has no parent {value}.",
        GitOperationErrorKind.NoOperationInProgress =>
            "No merge, rebase, cherry-pick, revert or patch apply is in progress.",
        GitOperationErrorKind.HeadMoved => "HEAD moved since this was chosen, so nothing was changed.",
        GitOperationErrorKind.RebaseWouldConflict =>
            (localChanges ? "Your uncommitted changes would conflict with the rebased branch" : "The rebase would stop on conflicts")
            + (paths.Count == 0 ? "" : " in " + PathList(paths))
            + ", so nothing was changed: the branch and your changes are as they were.",
        GitOperationErrorKind.InvalidRemoteURL => "That is not a valid remote URL.",
        GitOperationErrorKind.InvalidRefspec => $"\"{value}\" is not a ref and a new branch name.",
        GitOperationErrorKind.InvalidWorktreePath =>
            $"{value} cannot be a new worktree: its parent folder must exist and it must not.",
        GitOperationErrorKind.NotAWorktree => $"{value} is not a worktree of this repository.",
        GitOperationErrorKind.MainWorktree => "The main worktree cannot be removed.",
        GitOperationErrorKind.CurrentWorktree => "This tab's own worktree cannot be removed from here.",
        GitOperationErrorKind.PullWouldConflict =>
            $"Pulling {value} would stop on conflicts"
            + (paths.Count == 0 ? "" : " in " + PathList(paths))
            + $", so nothing was changed: {value} is as it was.",
        GitOperationErrorKind.PullNeedsCheckout =>
            $"{value} can only be pulled once it is checked out ({reason}), so nothing was changed.",
        GitOperationErrorKind.GitDirOnShare =>
            "This repository's git folder is on a network share while its files are on this computer, so Histq cannot check the files git would put back (for a commit, its auto-stash) and stopped before git changed your files. It can be done from a terminal.",
        GitOperationErrorKind.UnreadablePath =>
            "A path in this change is not valid UTF-8, so Histq cannot check where git would write it and stopped before git changed your files. It can be done from a terminal.",
        _ => $"Histq does not support {value}.",
    };

    /// <summary>"a", "a and b", "a, b and c"; more than five: the first four and "N other files".</summary>
    private static string PathList(IReadOnlyList<string> paths)
    {
        List<string> shown = paths.Count > 5
            ? [.. paths.Take(4), string.Create(CultureInfo.InvariantCulture, $"{paths.Count - 4} other files")]
            : [.. paths];
        return shown.Count == 1 ? shown[0] : string.Join(", ", shown.Take(shown.Count - 1)) + " and " + shown[^1];
    }
}

/// <summary>
/// A network command that failed to sign in after the token gate kept the account token back for
/// <see cref="Reason"/>; <see cref="Error"/> is git's own failure (<see cref="GitErrorKind.Auth"/>). The message is git's
/// words with each URL's userinfo removed (<see cref="DisplayText.RedactUrlCredentials"/>; the UI's hint says why the
/// token was not sent). Equal when the reason and git's error are equal. Ported from
/// GitOperations.swift at 24127bc (NetworkTokenWithheld; message from RepoSession.swift 7178-7180).
/// </summary>
public sealed class NetworkTokenWithheld(NetworkTokenWithheld.WithheldReason reason, GitError error)
    : Exception(
        string.IsNullOrWhiteSpace(error.StderrTail) ? "git failed." : DisplayText.RedactUrlCredentials(error.StderrTail),
        error),
        IEquatable<NetworkTokenWithheld>
{
    /// <summary>Why the gate kept the token back. Names and keys are raw: sanitize them to show them.</summary>
    public abstract record WithheldReason
    {
        private WithheldReason()
        {
        }

        /// <summary>The repository's own config sets these network keys.</summary>
        public sealed record RepoNetworkConfig(IReadOnlyList<string> Keys) : WithheldReason
        {
            public bool Equals(RepoNetworkConfig? other) =>
                other is not null && Keys.SequenceEqual(other.Keys, StringComparer.Ordinal);

            public override int GetHashCode() => Keys.Count;
        }

        /// <summary>The repository has submodules and these recursion keys are on.</summary>
        public sealed record SubmoduleRecursion(IReadOnlyList<string> Keys) : WithheldReason
        {
            public bool Equals(SubmoduleRecursion? other) =>
                other is not null && Keys.SequenceEqual(other.Keys, StringComparer.Ordinal);

            public override int GetHashCode() => Keys.Count;
        }

        /// <summary>A fetch of a remote whose URL is <c>https://&lt;host&gt;/...</c> for a host the profile has no
        /// account for.</summary>
        public sealed record NoAccount(string Host) : WithheldReason;

        /// <summary>A fetch of the remote <paramref name="Name"/>, which a remote group of the same name
        /// (<c>remotes.&lt;name&gt;</c>) shadows.</summary>
        public sealed record RemoteGroup(string Name) : WithheldReason;
    }

    public WithheldReason Reason { get; } = reason;

    public GitError Error { get; } = error;

    public bool Equals(NetworkTokenWithheld? other) =>
        other is not null && Reason.Equals(other.Reason) && Error.Equals(other.Error);

    public override bool Equals(object? obj) => Equals(obj as NetworkTokenWithheld);

    public override int GetHashCode() => HashCode.Combine(Reason, Error);
}

/// <summary>
/// A fetch of several remotes in which some failed: the others were still fetched. Each failure is git's own
/// (<see cref="GitError"/>), or <see cref="NetworkTokenWithheld"/> when its sign-in failed after the token was kept
/// back. The message lists each failed remote with git's words (its error's message when git said nothing), each URL's
/// userinfo removed (<see cref="DisplayText.RedactUrlCredentials"/>); names and words are otherwise raw: sanitize them to
/// show them. Ported from GitOperations.swift at 24127bc (RemoteFetchFailure; message
/// from RepoSession.swift 7181-7184).
/// </summary>
public sealed class RemoteFetchFailure(
    IReadOnlyList<RemoteFetchFailure.Failure> failures,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>? tags = null)
    : Exception(DisplayText.RedactUrlCredentials(
        string.Join("\n", failures.Select(failure => $"{failure.Remote}: {Words(failure.Error)}"))))
{
    /// <summary>One failed remote and its error.</summary>
    public sealed record Failure(string Remote, Exception Error);

    public IReadOnlyList<Failure> Failures { get; } = failures;

    /// <summary>The tags of each remote that fetched and was listed after it, name to peeled object id (background
    /// fetch); empty elsewhere.</summary>
    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Tags { get; } =
        tags ?? new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);

    private static string Words(Exception error)
    {
        var git = (error as NetworkTokenWithheld)?.Error ?? error as GitError;
        return git is not null && !string.IsNullOrWhiteSpace(git.StderrTail) ? git.StderrTail.Trim() : error.Message.Trim();
    }
}

public sealed partial class GitOperations
{
    /// <summary>Per-commit signing on top of the <c>commit.gpgSign</c> default.</summary>
    public enum CommitSigning
    {
        ProfileDefault,
        Sign,
        NoSign,
    }

    /// <summary>Where <see cref="IgnoreAsync"/> adds its line.</summary>
    public enum IgnoreFile
    {
        /// <summary>The <c>.gitignore</c> at the worktree's top level (committed, shared).</summary>
        Gitignore,

        /// <summary><c>info/exclude</c> in the git dir (<c>rev-parse --git-path</c>; a linked worktree uses the main
        /// repo's): this clone only.</summary>
        InfoExclude,
    }

    /// <summary>The marker files of an auto-stash a stopped merge or rebase holds, which git puts back on continue or
    /// abort.</summary>
    private static readonly string[] AutostashFiles = ["MERGE_AUTOSTASH", "rebase-merge/autostash", "rebase-apply/autostash"];

    /// <summary>The time limit of one network command when none is given.</summary>
    public static readonly TimeSpan DefaultNetworkTimeout = TimeSpan.FromSeconds(600);

    /// <summary>
    /// The profile's account tokens and what the token gate needs to decide, command by command, which git gets: the
    /// hardened <see cref="GitInvocation.Access.Network"/> environment is built per command from
    /// <see cref="Profile"/>, <see cref="Base"/> and the credentials the gate attached. Ported from GitOperations.swift
    /// at 24127bc (NetworkCredential).
    /// </summary>
    public sealed record NetworkCredential(
        Profile? Profile, IReadOnlyDictionary<string, string> Base, IReadOnlyList<GitCredential> Credentials);

    /// <param name="env">The write environment (<c>GitInvocation.Environment(profile, base, Access.Write)</c>):
    /// identity, signing, ssh.</param>
    /// <param name="journal">Records the undoable operations of this worktree; null = no undo.</param>
    /// <param name="networkEnv">The environment of network commands that do not get a token; null = <paramref name="env"/>.</param>
    /// <param name="credential">The tokens for network commands that pass the gate (<see cref="NetworkExecAsync"/>);
    /// null = never a token.</param>
    /// <param name="networkTimeout">The time limit of one network command (git is stopped after it); null =
    /// <see cref="DefaultNetworkTimeout"/>. Local writes never get one.</param>
    /// <remarks>Ported from GitOperations.swift at 24127bc (init 180-191).</remarks>
    public GitOperations(
        GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, UndoJournal? journal = null,
        IReadOnlyDictionary<string, string>? networkEnv = null, NetworkCredential? credential = null,
        TimeSpan? networkTimeout = null)
    {
        Runner = runner;
        Cwd = cwd;
        Env = env;
        Journal = journal;
        NetworkEnv = networkEnv ?? env;
        Credential = credential;
        NetworkTimeout = networkTimeout ?? DefaultNetworkTimeout;
    }

    /// <summary>The usual setup: <c>env</c> (and <see cref="NetworkEnv"/>) is <paramref name="profile"/>'s write
    /// environment over <paramref name="base"/>, and each of <paramref name="credentials"/> goes only to the network
    /// commands the gate lets have it. Ported from GitOperations.swift at 24127bc (init 195-204).</summary>
    public GitOperations(
        GitRunner runner, string cwd, Profile? profile, IReadOnlyDictionary<string, string> @base,
        UndoJournal? journal = null, IReadOnlyList<GitCredential>? credentials = null, TimeSpan? networkTimeout = null)
        : this(runner, cwd, GitInvocation.Environment(profile, @base, GitInvocation.Access.Write), journal,
            credential: credentials is null || credentials.Count == 0
                ? null : new NetworkCredential(profile, @base, credentials),
            networkTimeout: networkTimeout)
    {
    }

    /// <summary>A copy of <paramref name="source"/> whose network commands stop at <paramref name="deadline"/>.</summary>
    private GitOperations(GitOperations source, long deadline)
        : this(source.Runner, source.Cwd, source.Env, source.Journal, source.NetworkEnv, source.Credential,
            source.NetworkTimeout)
    {
        _networkDeadline = deadline;
    }

    /// <summary>When set (a <see cref="Stopwatch"/> timestamp), network commands stop at this instant instead of
    /// after <see cref="NetworkTimeout"/> (<see cref="WithNetworkDeadline"/>).</summary>
    private readonly long? _networkDeadline;

    public GitRunner Runner { get; }

    /// <summary>The worktree folder the operations run in.</summary>
    public string Cwd { get; }

    public IReadOnlyDictionary<string, string> Env { get; }

    public UndoJournal? Journal { get; }

    /// <summary>The environment of network commands (fetch, pull, push and their compound steps) that do not get a
    /// token: the user's own helpers, ssh allowed. Defaults to <see cref="Env"/>.</summary>
    public IReadOnlyDictionary<string, string> NetworkEnv { get; }

    /// <summary>The tokens for network commands that pass the gate (<see cref="NetworkExecAsync"/>); null = never a
    /// token.</summary>
    public NetworkCredential? Credential { get; }

    /// <summary>The time limit of one network command (git is stopped after it).</summary>
    public TimeSpan NetworkTimeout { get; }

    // Commit.

    /// <summary>Commits the index with <paramref name="message"/> (passed on stdin, kept as written). A commit that
    /// concludes a merge begun with <c>--autostash</c> puts its <c>MERGE_AUTOSTASH</c> back (git does whenever the file
    /// exists): refused with <see cref="GitOperationErrorKind.PathInsideLink"/> when a file of that auto-stash lies below
    /// a link.</summary>
    public Task CommitAsync(string message, CommitSigning signing = CommitSigning.ProfileDefault, CancellationToken ct = default) =>
        JournaledAsync(UndoJournal.Kind.Commit, $"Commit \"{Subject(message)}\"", UndoJournal.Mode.Index,
            ops => ops.ExecAsync(
                [.. NoDirectoryRenames, "commit", "--file=-", .. SigningFlags(signing)], Encoding.UTF8.GetBytes(message)),
            completesOperation: true, guard: ops => ops.RequireAutostashInsideAsync(), ct: ct);

    /// <summary>Amends HEAD with the index; a null <paramref name="message"/> keeps the current message. Like
    /// <see cref="CommitAsync"/>, git puts a <c>MERGE_AUTOSTASH</c> back here too, so its files are listed first.</summary>
    public Task AmendAsync(string? message, CommitSigning signing = CommitSigning.ProfileDefault, CancellationToken ct = default)
    {
        string[] flags = [.. NoDirectoryRenames, "commit", "--amend", .. SigningFlags(signing)];
        return JournaledAsync(UndoJournal.Kind.Amend, "Amend last commit", UndoJournal.Mode.Index,
            ops => message is null
                ? ops.ExecAsync([.. flags, "--no-edit"])
                : ops.ExecAsync([.. flags, "--file=-"], Encoding.UTF8.GetBytes(message)),
            guard: ops => ops.RequireAutostashInsideAsync(), ct: ct);
    }

    /// <summary>
    /// Replaces the message of <paramref name="commit"/>, which must still be HEAD (else <c>update-ref</c> refuses),
    /// keeping its tree, parents and author. Only the message changes: the index and working tree stay as they are, and
    /// git hooks do not run (<c>commit-tree</c> + <c>update-ref</c>). <c>commit-tree</c> ignores
    /// <c>commit.gpgSign</c>, so with <see cref="CommitSigning.ProfileDefault"/> it is read here and the new commit is
    /// signed when it is true. The message is written byte for byte (a final newline added when missing).
    /// </summary>
    public Task EditHeadMessageAsync(
        string commit, string message, CommitSigning signing = CommitSigning.ProfileDefault, CancellationToken ct = default)
    {
        if (!IsObjectID(commit))
        {
            throw new GitOperationError(GitOperationErrorKind.InvalidObjectID, commit);
        }

        if (string.IsNullOrWhiteSpace(message))
        {
            throw new GitOperationError(GitOperationErrorKind.Unsupported, "an empty commit message");
        }

        var text = message.EndsWith('\n') ? message : message + "\n";
        return JournaledAsync(UndoJournal.Kind.Amend, $"Edit message of \"{Subject(message)}\"", UndoJournal.Mode.Index,
            async ops =>
            {
                var info = (await ops.ExecAsync(
                    ["log", "-1", "--no-show-signature", "--format=%P%x00%an%x00%ae%x00%ad", "--date=raw",
                     "--end-of-options", commit, "--"]).ConfigureAwait(false)).Text.Trim('\n', '\r');
                var fields = info.Split('\0');
                if (fields.Length != 4)
                {
                    throw new GitOperationError(GitOperationErrorKind.InvalidObjectID, commit);
                }

                var parents = fields[0].Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .SelectMany(parent => new[] { "-p", parent });
                var author = new Dictionary<string, string>
                {
                    ["GIT_AUTHOR_NAME"] = fields[1],
                    ["GIT_AUTHOR_EMAIL"] = fields[2],
                    ["GIT_AUTHOR_DATE"] = "@" + fields[3],
                };
                var signingFlags = await ops.ProfileSigningFlagsAsync(signing).ConfigureAwait(false);
                var created = (await ops.ExecAsync(
                    ["commit-tree", .. signingFlags, .. parents, "-F", "-", commit + "^{tree}"],
                    Encoding.UTF8.GetBytes(text), extraEnv: author).ConfigureAwait(false)).Text.Trim();
                await ops.ExecAsync(["update-ref", "-m", $"commit (amend): {Subject(message)}", "HEAD", created, commit])
                    .ConfigureAwait(false);
            },
            ct: ct);
    }

    // Stage, unstage, discard.

    /// <summary>Stages <paramref name="paths"/> (new, modified and deleted files). Undo puts the index back as it
    /// was.</summary>
    public Task StageAsync(IReadOnlyList<string> paths, CancellationToken ct = default)
    {
        RequirePaths(paths, Cwd);
        return JournaledAsync(UndoJournal.Kind.Stage, "Stage changes", UndoJournal.Mode.Index,
            ops => ops.ExecAsync(["--literal-pathspecs", "add", "-A", "--", .. paths]), ct: ct);
    }

    public Task StageAllAsync(CancellationToken ct = default) =>
        JournaledAsync(UndoJournal.Kind.Stage, "Stage all changes", UndoJournal.Mode.Index,
            ops => ops.ExecAsync(["add", "-A"]), ct: ct);

    /// <summary>Resets the index entries of <paramref name="paths"/> to HEAD (works on an unborn branch too).</summary>
    public Task UnstageAsync(IReadOnlyList<string> paths, CancellationToken ct = default)
    {
        RequirePaths(paths, Cwd);
        return JournaledAsync(UndoJournal.Kind.Unstage, "Unstage changes", UndoJournal.Mode.Index,
            ops => ops.ExecAsync(["--literal-pathspecs", "reset", "-q", "--", .. paths]), ct: ct);
    }

    public Task UnstageAllAsync(CancellationToken ct = default) =>
        JournaledAsync(UndoJournal.Kind.Unstage, "Unstage all changes", UndoJournal.Mode.Index,
            ops => ops.ExecAsync(["reset", "-q"]), ct: ct);

    /// <summary>
    /// Discards the unstaged changes of tracked <paramref name="paths"/> (the working tree takes the index version). A
    /// gitlink (a moved submodule) is left out of the journaled restore; one that is checked out goes back to its
    /// recorded commit by a submodule update in the same lane, after the files (not journaled: the journal skips
    /// gitlinks), whatever its configured update mode; one that is not checked out is left alone. Throws
    /// <see cref="SubmoduleUpdateFailure"/> when a submodule failed to update or, not initialized, stays away from its
    /// recorded commit, and <see cref="GitOperationError"/> (<see cref="GitOperationErrorKind.PathInsideLink"/>) when a
    /// submodule's folder is below a link, is one or holds one.
    /// </summary>
    public async Task DiscardAsync(IReadOnlyList<string> paths, CancellationToken ct = default)
    {
        RequirePaths(paths, Cwd);
        var links = await GitlinksAsync(paths, ct).ConfigureAwait(false);
        var files = paths.Where(path => !links.All.Contains(path)).ToList();
        if (files.Count == 0)
        {
            if (links.CheckedOut.Count > 0)
            {
                await LaneAsync(ops => ops.UpdateGitlinksAsync(links.CheckedOut), ct).ConfigureAwait(false);
            }

            return;
        }

        var content = new UndoJournal.ContentScope(files, null);
        // In `after`: it runs once the files' entry is recorded, so a failed submodule update keeps that entry.
        await JournaledAsync(UndoJournal.Kind.Discard, "Discard changes", UndoJournal.Mode.Discard,
            ops => ops.ExecAsync(["--literal-pathspecs", "restore", "--worktree", "--", .. files]),
            content: content,
            guard: ops => ops.RequireWritesInsideAsync(
                ["--literal-pathspecs", "diff", "--name-only", "-z", "--no-renames", "--no-ext-diff", "--no-relative",
                 "--", .. files]),
            after: (ops, _, error) => error is null && links.CheckedOut.Count > 0
                ? ops.UpdateGitlinksAsync(links.CheckedOut)
                : Task.CompletedTask,
            ct: ct).ConfigureAwait(false);
    }

    /// <summary>Deletes the untracked files or folders <paramref name="paths"/>.</summary>
    public Task RemoveUntrackedAsync(IReadOnlyList<string> paths, CancellationToken ct = default)
    {
        RequirePaths(paths, Cwd);
        return JournaledAsync(UndoJournal.Kind.Discard, "Delete untracked files", UndoJournal.Mode.Discard,
            ops => ops.ExecAsync(["--literal-pathspecs", "clean", "-f", "-d", "-q", "--", .. paths]),
            content: new UndoJournal.ContentScope([], paths), ct: ct);
    }

    /// <summary>"Discard all unstaged": <c>restore .</c> (staged changes and untracked files stay). Refused with
    /// <see cref="GitOperationErrorKind.PathInsideLink"/> when a changed file lies below a link (a tracked folder
    /// replaced by a junction: git would overwrite the file it points at).</summary>
    public Task DiscardAllUnstagedAsync(CancellationToken ct = default) =>
        JournaledAsync(UndoJournal.Kind.Discard, "Discard all unstaged changes", UndoJournal.Mode.Discard,
            ops => ops.ExecAsync(["restore", "--worktree", "--", "."]),
            content: new UndoJournal.ContentScope(["."], null), guard: ops => ops.RequireChangesInsideAsync(), ct: ct);

    /// <summary>"Discard all": <c>reset --hard</c> (index and tracked files back to HEAD), plus <c>clean -fd</c> when
    /// <paramref name="includingUntracked"/>. The caller confirms first. Refused like <see cref="DiscardAllUnstagedAsync"/>
    /// when a changed file lies below a link (<c>clean</c> with no path removes a link itself, never what it points
    /// at).</summary>
    public Task DiscardAllAsync(bool includingUntracked, CancellationToken ct = default)
    {
        // `reset --hard` covers the whole worktree, `clean` (no pathspec) only the folder of `Cwd`.
        var content = new UndoJournal.ContentScope(["."], includingUntracked ? ["."] : null, WholeWorktree: true);
        return JournaledAsync(UndoJournal.Kind.Discard, "Discard all changes", UndoJournal.Mode.Discard,
            async ops =>
            {
                await ops.ExecAsync(["reset", "-q", "--hard"]).ConfigureAwait(false);
                if (includingUntracked)
                {
                    await ops.ExecAsync(["clean", "-f", "-d", "-q"]).ConfigureAwait(false);
                }
            },
            content: content, guard: ops => ops.RequireChangesInsideAsync(), ct: ct);
    }

    // Ignore.

    /// <summary>
    /// Appends <paramref name="pattern"/> as one line to <paramref name="file"/>, in one lane. The existing bytes stay as
    /// they are (a missing final newline is added first; CRLF lines are kept); the result is written to a temp file and
    /// moved over, keeping the file's mode. A symlinked file or parent folder (a junction too), or one on a share the
    /// worktree is not on, throws <see cref="UndoError"/> (<see cref="UndoErrorKind.UnsafePath"/>; a missing
    /// <c>info</c> folder is made); an empty pattern or one with a line break throws <see cref="GitOperationError"/>.
    /// Not journaled: undo covers refs, the index and HEAD, not this file.
    /// </summary>
    public Task IgnoreAsync(string pattern, IgnoreFile file, CancellationToken ct = default)
    {
        if (pattern.Length == 0 || pattern.Any(c => c is '\n' or '\r' or '\v' or '\f' or '\u0085' or '\u2028' or '\u2029'))
        {
            throw new GitOperationError(GitOperationErrorKind.Unsupported, "an ignore pattern that is empty or has a line break");
        }

        return LaneAsync(async ops =>
        {
            // Not `--path-format=absolute` for the exclude file: it resolves a symlinked `info` folder, which must be
            // refused instead.
            string[] args = file == IgnoreFile.Gitignore
                ? ["rev-parse", "--show-toplevel"]
                : ["rev-parse", "--git-path", "info/exclude"];
            var text = (await ops.ExecAsync(args).ConfigureAwait(false)).Text;
            var printed = text.EndsWith('\n') ? text[..^1] : text;
            var path = file == IgnoreFile.Gitignore || PathFlavor.Host.IsAbsolute(printed) || PathFlavor.Host.IsUncOrDevice(printed)
                ? printed
                : Path.Combine(ops.Cwd, printed);
            var local = LocalPath(path, ops.Cwd) ?? throw UndoError.UnsafePath(path);
            var target = file == IgnoreFile.Gitignore ? Path.Combine(local, ".gitignore") : Path.GetFullPath(local);
            AppendLine(Encoding.UTF8.GetBytes(pattern + "\n"), target);
            return true;
        }, ct);
    }

    /// <summary>The ignore line for one file, anchored at the top level: <c>/&lt;path&gt;</c> (<paramref name="path"/>
    /// relative to the worktree's top level, as <c>git status</c> gives it).</summary>
    public static string IgnorePatternForFile(string path) => "/" + IgnoreEscaped(path);

    /// <summary>The ignore line for every file ending in <c>.&lt;ext&gt;</c>, in any folder.</summary>
    public static string IgnorePatternForExtension(string extension) => "*." + IgnoreEscaped(extension);

    /// <summary>The ignore line for one folder (relative to the top level, no trailing slash), anchored:
    /// <c>/&lt;dir&gt;/</c>.</summary>
    public static string IgnorePatternForFolder(string path) => "/" + IgnoreEscaped(path) + "/";

    /// <summary>Appends <paramref name="line"/> to <paramref name="file"/> (atomic write, mode kept off Windows): refuses
    /// a linked file or parent folder, makes a missing parent folder, adds a final newline to content that lacks
    /// one.</summary>
    private static void AppendLine(byte[] line, string file)
    {
        var folder = Path.GetDirectoryName(file) ?? throw UndoError.UnsafePath(file);
        switch (RepoPath.Lstat(folder))
        {
            case RepoPath.EntryKind.Directory:
                break;
            case RepoPath.EntryKind.Missing when Path.GetDirectoryName(folder) is { } parent
                                                 && RepoPath.Lstat(parent) == RepoPath.EntryKind.Directory:
                Directory.CreateDirectory(folder);
                break;
            default:
                throw UndoError.UnsafePath(file);
        }

        var content = new List<byte>();
        UnixFileMode? mode = null;
        switch (RepoPath.Lstat(file))
        {
            case RepoPath.EntryKind.File:
                content.AddRange(File.ReadAllBytes(file));
                mode = OperatingSystem.IsWindows() ? null : File.GetUnixFileMode(file);
                break;
            case RepoPath.EntryKind.Missing:
                break;
            default:
                throw UndoError.UnsafePath(file);
        }

        if (content.Count > 0 && content[^1] != (byte)'\n')
        {
            content.Add((byte)'\n');
        }

        content.AddRange(line);
        AtomicFile.Write(file, [.. content]);
        if (!OperatingSystem.IsWindows())
        {
            // A new file gets 644, as git writes it (AtomicFile makes it 600).
            File.SetUnixFileMode(file, mode ?? (UnixFileMode)0b110_100_100);
        }
    }

    /// <summary><paramref name="text"/> with gitignore's special characters backslash-escaped so it matches only
    /// itself: <c>\ * ? [</c> anywhere, a leading <c>#</c> or <c>!</c>, and each trailing space.</summary>
    private static string IgnoreEscaped(string text)
    {
        var kept = text.TrimEnd(' ').Length;
        var escaped = new StringBuilder();
        for (var offset = 0; offset < text.Length; offset++)
        {
            var c = text[offset];
            if (c is '\\' or '*' or '?' or '[' || (offset == 0 && c is '#' or '!') || offset >= kept)
            {
                escaped.Append('\\');
            }

            escaped.Append(c);
        }

        return escaped.ToString();
    }

    // Undo and redo.

    /// <summary>
    /// Puts the repository back in the state before the last journaled operation and returns that operation. Throws
    /// <see cref="UndoError"/> (<see cref="UndoErrorKind.RepositoryChanged"/> when something else changed HEAD, a
    /// touched branch, the index or the discarded files since; <see cref="UndoErrorKind.ObjectsMissing"/> after
    /// <c>git gc</c> pruned what it needs).
    /// </summary>
    public Task<UndoJournal.Entry> UndoAsync(CancellationToken ct = default) => StepAsync(UndoJournal.Direction.Undo, ct);

    /// <summary>Replays the last undone operation's after-state and returns that operation. Throws like
    /// <see cref="UndoAsync"/>.</summary>
    public Task<UndoJournal.Entry> RedoAsync(CancellationToken ct = default) => StepAsync(UndoJournal.Direction.Redo, ct);

    private Task<UndoJournal.Entry> StepAsync(UndoJournal.Direction direction, CancellationToken ct)
    {
        var journal = Journal ?? throw new UndoError(UndoErrorKind.NoJournal);
        return LaneAsync(ops => journal.StepAsync(direction, ops), ct);
    }

    // Maintenance (ported from GitOperations.swift at d4ecc67, optimizeRepository 1159-1167).

    /// <summary>Optimize Repository's fixed arguments: the commit-graph of every reachable commit, with changed-path
    /// Bloom filters, written as a split chain. No user text ever reaches them.</summary>
    public static IReadOnlyList<string> OptimizeRepositoryArguments { get; } =
        ["commit-graph", "write", "--reachable", "--split", "--changed-paths"];

    /// <summary>
    /// Writes the commit-graph (<see cref="OptimizeRepositoryArguments"/>) so the log and the graph read faster in big
    /// repos. No timeout (a local write has none; a huge repo takes minutes) and not journaled: it changes no ref, index
    /// or working tree. Outside the write lane, so the writes started meanwhile do not wait minutes behind it: git takes
    /// its own <c>commit-graph-chain.lock</c> (as <c>git maintenance</c> does when it runs the same write beside other
    /// commands).
    /// </summary>
    public Task OptimizeRepositoryAsync() => ExecAsync(OptimizeRepositoryArguments);

    // Validation.

    /// <summary>A new local branch name: not empty, no leading <c>-</c>, not <c>HEAD</c>, and
    /// <c>refs/heads/&lt;name&gt;</c> passes <c>git check-ref-format</c>.</summary>
    public async Task ValidateBranchNameAsync(string name)
    {
        if (!IsSafeName(name) || name == "HEAD" || !await CheckRefFormatAsync("refs/heads/" + name).ConfigureAwait(false))
        {
            throw new GitOperationError(GitOperationErrorKind.InvalidBranchName, name);
        }
    }

    /// <summary>A new tag name: not empty, no leading <c>-</c>, and <c>refs/tags/&lt;name&gt;</c> passes
    /// <c>git check-ref-format</c>.</summary>
    public async Task ValidateTagNameAsync(string name)
    {
        if (!IsSafeName(name) || !await CheckRefFormatAsync("refs/tags/" + name).ConfigureAwait(false))
        {
            throw new GitOperationError(GitOperationErrorKind.InvalidTagName, name);
        }
    }

    /// <summary>4 to 64 ASCII hex digits.</summary>
    public static bool IsObjectID(string text) => text.Length is >= 4 and <= 64 && text.All(char.IsAsciiHexDigit);

    // Helpers.

    /// <summary>
    /// Runs the op <paramref name="name"/> of OPERATIONS or UNDO in histq_core.h, its gits in <see cref="Cwd"/> with
    /// <see cref="Env"/>, and makes its value with <paramref name="unpack"/>. <paramref name="fields"/>: what its
    /// request has besides the REPO, with the names of the header. <paramref name="journal"/>: another one than
    /// <see cref="Journal"/>. <paramref name="writes"/>: only call it from inside the lane then, and what it did counts
    /// more than a cancel (<see cref="NativeCore.WriteAsync"/>). Throws what <see cref="OperationErrors"/> makes.
    /// </summary>
    internal Task<T> RunOpAsync<T>(
        string name, Dictionary<string, object?> fields, Func<CoreView, T> unpack, UndoJournal? journal = null,
        bool writes = false, CancellationToken ct = default)
    {
        journal ??= Journal;
        // A dictionary, because every key must be there, also one that is null.
        return CoreReads.RunAsync(
            name, git => new Dictionary<string, object?>(fields)
            {
                ["git"] = git,
                ["journal"] = journal?.File,
                ["limits"] = UndoJournal.Limits(journal?.Limit ?? 0),
                ["rules"] = RepoRules,
            }, unpack, Runner, Cwd, Env, ct, mapError: OperationErrors.Of, writes: writes);
    }

    /// <summary>The RULES of a REPO: those of Windows, also where the tests run on the Mac.</summary>
    private static readonly object RepoRules = new
    {
        Path = "windows",
        // Git for Windows takes a junction for a plain folder and writes through it.
        Links = "refuse",
        DirectoryRenames = false,
        AutostashConfig = false,
        ListedRemotes = true,
        ProtocolFromUser = false,
    };

    internal async Task<bool> CheckRefFormatAsync(string reference)
    {
        try
        {
            return (await Runner.RunAsync(["check-ref-format", reference], Cwd, Env, allowedExitCodes: [0, 1])
                .ConfigureAwait(false)).ExitCode == 0;
        }
        catch (GitError)
        {
            return false;
        }
    }

    /// <summary>
    /// <paramref name="printed"/>, an absolute path git printed for the worktree at <paramref name="cwd"/>, made native;
    /// null when it is not absolute, or is a UNC or device path while <paramref name="cwd"/> is not (a repo's
    /// <c>.git</c> file or <c>core.worktree</c> that names a share: no file call goes there).
    /// </summary>
    internal static string? LocalPath(string printed, string cwd)
    {
        var flavor = PathFlavor.Host;
        if (printed.Length == 0)
        {
            return null;
        }

        var native = StashWorktreeReader.NativePath(printed);
        if (!flavor.IsAbsolute(native))
        {
            return null;
        }

        var remote = flavor.IsUncOrDevice(printed) || flavor.IsUncOrDevice(native);
        return remote && !flavor.IsUncOrDevice(cwd) ? null : native;
    }

    /// <summary>The same operations in <paramref name="folder"/> (the worktree's top level). The copy drops the
    /// credential and the network deadline on purpose: it only runs local writes.</summary>
    internal GitOperations InFolder(string folder) => new(Runner, folder, Env, Journal, NetworkEnv, networkTimeout: NetworkTimeout);

    /// <summary>The commit <c>refs/stash</c> points to; null without stashes. Inside the lane.</summary>
    internal async Task<string?> StashTopAsync()
    {
        var result = await ExecAsync(["rev-parse", "-q", "--verify", "refs/stash"], allowedExitCodes: [0, 1])
            .ConfigureAwait(false);
        return result.ExitCode == 0 ? result.Text.Trim('\n', '\r') : null;
    }

    /// <summary>Whether a stopped merge or rebase holds an auto-stash (<c>MERGE_AUTOSTASH</c>,
    /// <c>rebase-merge/autostash</c>, <c>rebase-apply/autostash</c>). Inside the lane.</summary>
    internal async Task<bool> AutostashPendingAsync() =>
        await MarkersAsync(AutostashFiles).ConfigureAwait(false) is { } found && found.Any(present => present);

    /// <summary>Whether each of the git-dir files <paramref name="names"/> exists (one <c>rev-parse</c>); null when git
    /// fails or prints something else (a path on a share among them).</summary>
    private async Task<bool[]?> MarkersAsync(IReadOnlyList<string> names)
    {
        try
        {
            var text = (await ExecAsync(
                ["rev-parse", "--path-format=absolute", .. names.SelectMany(name => new[] { "--git-path", name })])
                .ConfigureAwait(false)).Text;
            var paths = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(path => LocalPath(path, Cwd)).ToList();
            return paths.Count == names.Count && paths.All(path => path is not null)
                ? paths.Select(path => Path.Exists(path)).ToArray()
                : null;
        }
        catch (GitError)
        {
            return null;
        }
    }

    private static bool IsSafeName(string name) => name.Length > 0 && !name.StartsWith('-');

    /// <summary>
    /// Inside the lane, before a pathless discard: refuses with <see cref="GitOperationErrorKind.PathInsideLink"/> when a
    /// path with a staged or unstaged change (every path <c>restore .</c> or <c>reset --hard</c> could write, renames as
    /// both paths) lies below a link. Git for Windows takes a junction for a plain folder, so a tracked folder replaced
    /// by one shows its files as modified and both commands overwrite the files it points at.
    /// </summary>
    private async Task RequireChangesInsideAsync()
    {
        var top = (await UndoJournal.TopLevelAsync(this).ConfigureAwait(false)).Ops.Cwd;
        var output = (await ExecAsync(["status", "--porcelain=v1", "-z", "--untracked-files=no", "--no-renames"])
            .ConfigureAwait(false)).Stdout;
        // `XY <path>` records, top-level relative.
        RequireInside(top, RepoPath.ListedPaths(output, skip: 3));
    }

    /// <summary>Inside the lane: refuses with <see cref="GitOperationErrorKind.PathInsideLink"/> when a path that
    /// <paramref name="listing"/> (a <c>git diff --name-only -z --no-relative</c>, so top-level relative whatever
    /// <c>diff.relative</c> says) prints lies below a link: a folder pathspec may hold a junction the explicit paths do
    /// not show. <paramref name="stdin"/>: the listing's input (a <c>diff-tree --stdin</c>'s commits). The listing is
    /// decoded strictly (<see cref="RepoPath.ListedPaths"/>: a path that is not UTF-8 is refused with
    /// <see cref="GitOperationErrorKind.UnreadablePath"/>).</summary>
    internal async Task RequireWritesInsideAsync(IReadOnlyList<string> listing, byte[]? stdin = null)
    {
        var top = (await UndoJournal.TopLevelAsync(this).ConfigureAwait(false)).Ops.Cwd;
        var output = (await ExecAsync(listing, stdin).ConfigureAwait(false)).Stdout;
        RequireInside(top, RepoPath.ListedPaths(output));
    }

    /// <summary>
    /// Inside the lane, before a forced write that replaces whatever is at each listed file's path (a forced checkout of
    /// the listed files, am's 3-way fallback): refuses with <see cref="GitOperationErrorKind.PathInsideLink"/> when a
    /// path that <paramref name="listing"/> prints (an <c>ls-tree -r -z --full-name</c> or an <c>ls-files -s -z</c>,
    /// top-level relative, with modes: <see cref="RepoPath.ListedEntries"/>) lies below a link, is itself a folder link
    /// (<see cref="RepoPath.IsBelowLink"/>'s leaf), or is a real folder holding a folder link anywhere below it
    /// (<see cref="RepoPath.FirstLinkIn"/>, the value then the link's top-level relative path): git removes a folder at a
    /// file's path to write the file, and Git for Windows walks a junction there as a plain folder, deleting the files it
    /// points at. A true Windows symlink, at the path or below such a folder, is fine (git removes the link itself);
    /// this is the only guard that allows one (the walk passes <c>allowTrueSymlinks</c>, a worktree remove does not). A
    /// gitlink (mode 160000) is only checked for links above it: git never replaces a submodule's folder with a file.
    /// The files' folders are read once per call, and each folder walked once.
    /// </summary>
    internal async Task RequireReplacesInsideAsync(IReadOnlyList<string> listing)
    {
        var top = (await UndoJournal.TopLevelAsync(this).ConfigureAwait(false)).Ops.Cwd;
        var output = (await ExecAsync(listing).ConfigureAwait(false)).Stdout;
        var walks = new Dictionary<string, string?>(PathFlavor.Host.KeyComparer);
        var entries = RepoPath.ListedEntries(output);
        var below = RepoPath.AreBelowLink(top, [.. entries.Select(entry => entry.Path)], leaf: true);
        for (var index = 0; index < entries.Count; index++)
        {
            var (mode, path) = entries[index];
            var gitlink = mode == "160000";
            if (gitlink ? RepoPath.IsBelowLink(top, path) : below[index])
            {
                throw new GitOperationError(GitOperationErrorKind.PathInsideLink, path);
            }

            var full = Path.Combine(top, path);
            if (gitlink || RepoPath.Lstat(full) != RepoPath.EntryKind.Directory)
            {
                continue;
            }

            if (!walks.TryGetValue(full, out var link))
            {
                link = RepoPath.FirstLinkIn(full, allowTrueSymlinks: true);
                walks.Add(full, link);
            }

            if (link is not null)
            {
                throw new GitOperationError(
                    GitOperationErrorKind.PathInsideLink,
                    Path.GetRelativePath(top, link).Replace(Path.DirectorySeparatorChar, '/'));
            }
        }
    }

    /// <summary>The first of <paramref name="paths"/> (relative to <paramref name="top"/>) below a link throws; each
    /// folder is read once.</summary>
    private static void RequireInside(string top, IReadOnlyList<string> paths)
    {
        if (RepoPath.FirstBelowLink(top, paths) is { } linked)
        {
            throw new GitOperationError(GitOperationErrorKind.PathInsideLink, linked);
        }
    }

    /// <summary>
    /// At least one path, and none git could reach outside the worktree through (<see cref="RepoPath.IsBelowLink"/>):
    /// Git for Windows takes a junction for a plain folder (status lists its files as untracked), so <c>clean</c>,
    /// <c>restore</c> or <c>add</c> of <c>junc/x</c> would delete, overwrite or read the file outside the worktree, and
    /// git folds <c>x/../junc/y</c> to <c>junc/y</c>; so <c>..</c>, empty components and rooted paths are refused too
    /// (git status never prints them). Checked before git runs; a leaf that is a link itself is fine.
    /// </summary>
    private static void RequirePaths(IReadOnlyList<string> paths, string cwd)
    {
        if (paths.Count == 0)
        {
            throw new GitOperationError(GitOperationErrorKind.NoPaths);
        }

        if (RepoPath.FirstBelowLink(cwd, paths) is { } linked)
        {
            throw new GitOperationError(GitOperationErrorKind.PathInsideLink, linked);
        }
    }

    /// <summary>
    /// The gitlinks (mode 160000, stage 0 in the index) among <paramref name="paths"/>, by exact path, and those of them
    /// whose submodule is checked out (has its own <c>.git</c>, its folders not links). A read: runs before the lane.
    /// </summary>
    private async Task<(HashSet<string> All, List<string> CheckedOut)> GitlinksAsync(
        IReadOnlyList<string> paths, CancellationToken ct)
    {
        var output = await Runner.RunAsync(["--literal-pathspecs", "ls-files", "-s", "-z", "--", .. paths], Cwd, Env, ct: ct)
            .ConfigureAwait(false);
        var all = new HashSet<string>(StringComparer.Ordinal);
        var asked = new HashSet<string>(paths, StringComparer.Ordinal);
        // `<mode> <sha> <stage>\t<path>` per entry.
        foreach (var record in output.Text.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = record.IndexOf('\t', StringComparison.Ordinal);
            if (tab < 0)
            {
                continue;
            }

            var fields = record[..tab].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var path = record[(tab + 1)..];
            if (fields.Length == 3 && fields[0] == "160000" && fields[2] == "0" && asked.Contains(path))
            {
                all.Add(path);
            }
        }

        var checkedOut = all.Order(StringComparer.Ordinal).Where(IsCheckedOut).ToList();
        return (all, checkedOut);
    }

    /// <summary>Whether the submodule at <paramref name="path"/> has its own <c>.git</c> (file or folder), found without
    /// following a link.</summary>
    private bool IsCheckedOut(string path)
    {
        try
        {
            var folder = RepoPath.CheckedFolders(Cwd, path, create: false);
            return RepoPath.Lstat(folder) == RepoPath.EntryKind.Directory
                && RepoPath.Lstat(Path.Combine(folder, ".git")) is RepoPath.EntryKind.File or RepoPath.EntryKind.Directory;
        }
        catch (UndoError)
        {
            return false;
        }
    }

    /// <summary>Puts the checked-out submodules at <paramref name="gitlinks"/> back on their recorded commits (this
    /// level only, never initialized here; <see cref="UpdateLevelAsync"/> restoring). Only calls ExecAsync: it runs
    /// inside the caller's lane.</summary>
    private async Task UpdateGitlinksAsync(IReadOnlyList<string> gitlinks)
    {
        var report = await UpdateLevelAsync(gitlinks, initialize: false, recursive: false, prefix: "", restoring: true)
            .ConfigureAwait(false);
        if (report.Failures.Count > 0)
        {
            throw report;
        }
    }

    private static string[] SigningFlags(CommitSigning signing) => signing switch
    {
        CommitSigning.Sign => ["--gpg-sign"],
        CommitSigning.NoSign => ["--no-gpg-sign"],
        _ => [],
    };

    /// <summary>SigningFlags for <c>commit-tree</c>, which ignores <c>commit.gpgSign</c>: with
    /// <see cref="CommitSigning.ProfileDefault"/> it is read here (the profile's config included), <c>--gpg-sign</c> when
    /// it is true. Inside the lane.</summary>
    private async Task<string[]> ProfileSigningFlagsAsync(CommitSigning signing)
    {
        if (signing != CommitSigning.ProfileDefault)
        {
            return SigningFlags(signing);
        }

        var gpgSign = (await ExecAsync(["config", "--type=bool", "--get", "commit.gpgSign"], allowedExitCodes: [0, 1])
            .ConfigureAwait(false)).Text.Trim();
        return gpgSign == "true" ? ["--gpg-sign"] : [];
    }

    /// <summary>
    /// Runs an undoable operation in the lane between the journal's before- and after-snapshots (when there is a
    /// journal). <paramref name="refs"/>: the branches or tags it creates, deletes or renames (the journal adds HEAD's
    /// branch itself). <paramref name="completesOperation"/>: a commit, which may complete a merge, rebase, cherry-pick
    /// or revert that stopped earlier. A stopped pull's auto-stash that git puts in <c>refs/stash</c> meanwhile throws
    /// <see cref="GitErrorKind.AutostashKept"/>. <paramref name="guard"/> runs first in the lane and may refuse the
    /// operation before anything happens, so every refusal belongs there. <paramref name="before"/> runs after the
    /// auto-stash read and before the before-snapshot (an auto-stash push) and returns a value (the saved stash's hash)
    /// for <paramref name="after"/>, which runs once the entry is recorded (with the body's error when it threw, which
    /// is then rethrown unless <paramref name="after"/> throws its own); both also run without a journal.
    /// </summary>
    internal Task JournaledAsync(
        UndoJournal.Kind kind, string title, UndoJournal.Mode mode, Func<GitOperations, Task> body,
        IReadOnlyList<string>? refs = null, UndoJournal.ContentScope? content = null, bool completesOperation = false,
        Func<GitOperations, string?, Exception?, Task>? after = null, Func<GitOperations, Task>? guard = null,
        Func<GitOperations, Task<string?>>? before = null, CancellationToken ct = default)
    {
        var touched = refs ?? [];
        return LaneAsync(async ops =>
        {
            // Before anything is read or recorded: a refusal leaves the repo and the journal as they were.
            if (guard is not null)
            {
                await guard(ops).ConfigureAwait(false);
            }

            // A stopped pull's auto-stash comes back on a commit, and a reset, checkout or stash push that drops a
            // merge's state saves it: git keeps it in `refs/stash` and exits 0. Read before `before`, whose stash push is
            // such a drop. The same `rev-parse` looks for RepoState's marker files: when none exists no operation is in
            // progress, and `begin` need not read it (with `before`, whose push may change that, it always reads it).
            string[] files = [.. AutostashFiles, .. RepoState.OperationMarkers];
            var found = await ops.MarkersAsync(files).ConfigureAwait(false);
            var held = found is null
                ? await ops.AutostashPendingAsync().ConfigureAwait(false)
                : found.Take(AutostashFiles.Length).Any(present => present);
            var noOperation = before is null && found is not null
                && !found.Skip(AutostashFiles.Length).Any(present => present);
            var top = held ? await ops.StashTopAsync().ConfigureAwait(false) : null;
            var saved = before is null ? null : await before(ops).ConfigureAwait(false);
            var start = ops.Journal is { } journal
                ? await journal.BeginAsync(ops, touched, content, completesOperation, noOperation).ConfigureAwait(false)
                : null;
            try
            {
                await body(ops).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                if (start is not null)
                {
                    await ops.Journal!.FinishAsync(start, kind, title, mode, touched, succeeded: false, ops)
                        .ConfigureAwait(false);
                }

                if (after is not null)
                {
                    await after(ops, saved, error).ConfigureAwait(false);
                }

                throw;
            }

            if (start is not null)
            {
                await ops.Journal!.FinishAsync(start, kind, title, mode, touched, succeeded: true, ops).ConfigureAwait(false);
            }

            if (after is not null)
            {
                await after(ops, saved, null).ConfigureAwait(false);
            }

            if (held && await ops.StashTopAsync().ConfigureAwait(false) is { } now && now != top)
            {
                throw GitError.AutostashKept(now);
            }

            return true;
        }, ct);
    }

    /// <summary>
    /// Runs a <c>stash push</c> (<paramref name="push"/>, which only calls ExecAsync) in the lane between the journal's
    /// stash-save start and finish (when there is a journal), not through <see cref="JournaledAsync"/>: <c>refs/stash</c>
    /// is in no snapshot, so the save is its own entry. <paramref name="guard"/> runs first and may refuse the push
    /// before anything happens. The journal records it only when exactly one new stash is on top and every path it
    /// touched was recorded before (an empty push records nothing; <see cref="UndoJournal.FinishStashSaveAsync"/>).
    /// </summary>
    internal Task StashSaveJournaledAsync(
        Func<GitOperations, Task> push, Func<GitOperations, Task> guard, CancellationToken ct = default) =>
        LaneAsync(async ops =>
        {
            await guard(ops).ConfigureAwait(false);
            var start = ops.Journal is { } journal ? await journal.BeginStashSaveAsync(ops).ConfigureAwait(false) : null;
            await push(ops).ConfigureAwait(false);
            if (start is not null)
            {
                await ops.Journal!.FinishStashSaveAsync(start, ops).ConfigureAwait(false);
            }
        }, ct);

    /// <summary>
    /// One <c>stash apply</c> or <c>pop</c> (<paramref name="verb"/>) of the stash whose commit is
    /// <paramref name="hash"/>, in one lane: its <c>stash@{n}</c> is looked up first (a hash no longer listed throws
    /// <see cref="GitOperationErrorKind.StashNotFound"/>), then the files it writes are checked for links
    /// (<see cref="RequireStashWritesInsideAsync"/>), then the journal's stash-apply start is taken. One that stops on
    /// conflicts returns <c>Applied: false</c> instead of throwing (a pop then keeps its stash: git drops it only after a
    /// clean apply); one git refused (nothing applied) throws.
    /// </summary>
    internal Task<StashApplyOutcome> StashApplyJournaledAsync(string verb, string hash, CancellationToken ct = default) =>
        LaneAsync(async ops =>
        {
            var reference = await ops.StashRefAsync(hash).ConfigureAwait(false);
            await ops.RequireStashWritesInsideAsync(hash).ConfigureAwait(false);
            var wasUnmerged = await ops.HasUnmergedAsync().ConfigureAwait(false);
            var start = ops.Journal is { } journal
                ? await journal.BeginStashApplyAsync(hash, ops).ConfigureAwait(false)
                : null;
            try
            {
                await ops.ExecAsync([.. NoDirectoryRenames, "stash", verb, "--end-of-options", reference])
                    .ConfigureAwait(false);
            }
            catch (GitError)
            {
                if (wasUnmerged || !await ops.HasUnmergedAsync().ConfigureAwait(false))
                {
                    throw;
                }

                return new StashApplyOutcome(Applied: false, Undoable: false);
            }

            if (start is null || ops.Journal is not { } recording)
            {
                return new StashApplyOutcome(Applied: true, Undoable: false);
            }

            return new StashApplyOutcome(
                Applied: true, Undoable: await recording.FinishStashApplyAsync(start, verb == "pop", ops).ConfigureAwait(false));
        }, ct);

    /// <summary>An object id cut to 7 digits for a title; names stay as they are.</summary>
    internal static string ShortRevision(string revision) =>
        IsObjectID(revision) && revision.Length > 7 ? revision[..7] : revision;

    /// <summary>The first line of a commit message, cut to 50 characters for a menu title (raw).</summary>
    internal static string Subject(string message)
    {
        var line = message.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.TrimEnd('\r') ?? "";
        var info = new StringInfo(line);
        return info.LengthInTextElements > 50 ? info.SubstringByTextElements(0, 49) + "\u2026" : line;
    }

    /// <summary>Runs <paramref name="body"/> in the runner's write lane; <paramref name="ct"/> cancels only while it
    /// waits there. The body must only call <see cref="ExecAsync"/>, never another public operation.</summary>
    internal Task<T> LaneAsync<T>(Func<GitOperations, Task<T>> body, CancellationToken ct = default) =>
        Runner.MutateAsync(_ => body(this), ct);

    internal Task LaneAsync(Func<GitOperations, Task> body, CancellationToken ct = default) =>
        Runner.MutateAsync(_ => body(this), ct);

    /// <summary>
    /// Runs one command without taking the lane (only from inside it, or for a read-only network listing), with no
    /// cancellation. A local write (<paramref name="network"/> false) has no timeout and is never killed (the write
    /// policy) and runs with <see cref="Env"/>; a network command runs with <see cref="NetworkEnv"/> and stops after
    /// <see cref="NetworkTimeout"/>, or at the deadline of <see cref="WithNetworkDeadline"/> (none starts once it passed:
    /// <see cref="GitErrorKind.Timeout"/>). <paramref name="environment"/> replaces the environment (a token-carrying
    /// command); <paramref name="extraEnv"/> adds to it for this one command. Ported from GitOperations.swift at 24127bc
    /// (exec 1977-1990).
    /// </summary>
    internal Task<GitResult> ExecAsync(
        IReadOnlyList<string> args, byte[]? stdin = null, IReadOnlyCollection<int>? allowedExitCodes = null,
        IReadOnlyDictionary<string, string>? extraEnv = null, bool network = false,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        TimeSpan? timeout = null;
        if (network)
        {
            timeout = _networkDeadline is long deadline ? TimeLeft(deadline) : NetworkTimeout;
            // A zero time limit means no time at all (never "no limit").
            if (timeout <= TimeSpan.Zero)
            {
                return Task.FromException<GitResult>(GitError.Timeout());
            }
        }

        IReadOnlyDictionary<string, string> env = environment ?? (network ? NetworkEnv : Env);
        if (extraEnv is not null)
        {
            var merged = new Dictionary<string, string>(env, GitRunner.EnvironmentKeyComparer);
            foreach (var (key, value) in extraEnv)
            {
                merged[key] = value;
            }

            env = merged;
        }

        return Runner.RunAsync(args, Cwd, env, stdin, timeout, allowedExitCodes);
    }

    /// <summary>For a command whose URL is not the user's own choice: git and the guard then refuse a path, and https and
    /// ssh work as always.</summary>
    private static readonly Dictionary<string, string> NotFromUser = new() { ["GIT_PROTOCOL_FROM_USER"] = "0" };

    // Network: ported from GitOperations.swift at 24127bc (networkExec, tokenDecision, tokenEnvironment, withheldExec,
    // withNetworkDeadline 1992-2059; backgroundEnvironment 594-609).

    /// <summary>
    /// Runs one network command. It does not take the lane: a command that changes refs runs inside the caller's
    /// single <see cref="LaneAsync{T}"/> (one per public operation, never nested); a read-only listing
    /// (<c>ls-remote</c>) may run outside it. The gate decides first: with <see cref="GitInvocation.TokenDecision.Attach"/>
    /// (every URL <paramref name="target"/> contacts is <c>https://&lt;account host&gt;/...</c> and the repo sets no
    /// network key) git gets the attached credentials alone in the hardened <see cref="GitInvocation.Access.Network"/>
    /// environment, with no hook at all for a fetch; a push keeps the repo's pre-push hook, run without the token by a
    /// wrapper (<see cref="GitInvocation.PrePushHooksFolderAsync"/>), unless it is git-lfs's stub. Anything else runs
    /// with <see cref="NetworkEnv"/> and no token (<see cref="WithheldExecAsync{T}"/>). A null
    /// <paramref name="target"/> (git could not list the remotes) is no token. With <paramref name="isAsked"/> false the
    /// user did not choose the remote, and one that is a path is refused (<see cref="NotFromUser"/>).
    /// </summary>
    /// <exception cref="AskPassMissingError">A token-carrying command on Windows without histq-askpass.exe.</exception>
    internal async Task<GitResult> NetworkExecAsync(
        IReadOnlyList<string> args, GitInvocation.NetworkTarget? target, bool isAsked = true)
    {
        var extraEnv = isAsked ? null : NotFromUser;
        var decision = await TokenDecisionAsync(target).ConfigureAwait(false);
        if (decision is not GitInvocation.TokenDecision.Attach attach || Credential is not { } credential)
        {
            return await WithheldExecAsync(decision, () => ExecAsync(args, network: true, extraEnv: extraEnv))
                .ConfigureAwait(false);
        }

        if (target is not GitInvocation.NetworkTarget.Push)
        {
            return await ExecAsync(args, network: true, extraEnv: extraEnv,
                environment: TokenEnvironment(new GitInvocation.NetworkKind.Fetch(), credential, attach.Credentials))
                .ConfigureAwait(false);
        }

        // The write environment of the credential's profile: where git finds the hook, and what the hook sees.
        var hookEnv = GitInvocation.Environment(credential.Profile, credential.Base, GitInvocation.Access.Write);
        var hooks = await GitInvocation.PrePushHooksFolderAsync(Runner, Cwd, hookEnv, attach.Credentials)
            .ConfigureAwait(false);
        try
        {
            return await ExecAsync(args, network: true, extraEnv: extraEnv,
                environment: TokenEnvironment(new GitInvocation.NetworkKind.Push(hooks), credential, attach.Credentials))
                .ConfigureAwait(false);
        }
        finally
        {
            try
            {
                Directory.Delete(hooks, recursive: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Left in %TEMP%: it holds no secret.
            }
        }
    }

    /// <summary>The gate's decision for <paramref name="target"/>: no credential is
    /// <see cref="GitInvocation.TokenDecision.NoToken"/>, a null target
    /// <see cref="GitInvocation.TokenDecision.LookupFailed"/>.</summary>
    internal async Task<GitInvocation.TokenDecision> TokenDecisionAsync(GitInvocation.NetworkTarget? target)
    {
        if (Credential is not { } credential)
        {
            return new GitInvocation.TokenDecision.NoToken();
        }

        if (target is null)
        {
            return new GitInvocation.TokenDecision.LookupFailed();
        }

        return await GitInvocation.NetworkTokenAsync(target, credential.Credentials, credential.Base, Runner, Cwd)
            .ConfigureAwait(false);
    }

    /// <summary>The token-carrying environment of <paramref name="kind"/> with <paramref name="matched"/> alone: the
    /// credentials the gate's Attach gave this command, never the whole set of <paramref name="credential"/>.</summary>
    private static Dictionary<string, string> TokenEnvironment(
        GitInvocation.NetworkKind kind, NetworkCredential credential, IReadOnlyList<GitCredential> matched) =>
        GitInvocation.Environment(credential.Profile, credential.Base, GitInvocation.Access.Network(kind), matched);

    /// <summary>
    /// Runs a network command that did not get the token; when the repo's own network config, its submodule recursion
    /// or a remote group named like the fetched remote kept it back (<paramref name="decision"/>) and git then could not
    /// sign in (<see cref="GitErrorKind.Auth"/>), throws <see cref="NetworkTokenWithheld"/> so the message can say why.
    /// Any other decision (no token, another URL, a failed lookup) rethrows git's error as is.
    /// </summary>
    internal static async Task<T> WithheldExecAsync<T>(GitInvocation.TokenDecision decision, Func<Task<T>> body)
    {
        try
        {
            return await body().ConfigureAwait(false);
        }
        catch (GitError error) when (error.Kind == GitErrorKind.Auth && Withheld(decision) is { } reason)
        {
            throw new NetworkTokenWithheld(reason, error);
        }
    }

    private static NetworkTokenWithheld.WithheldReason? Withheld(GitInvocation.TokenDecision decision) => decision switch
    {
        GitInvocation.TokenDecision.RepoNetworkConfig config => new NetworkTokenWithheld.WithheldReason.RepoNetworkConfig(config.Keys),
        GitInvocation.TokenDecision.SubmoduleRecursion recursion =>
            new NetworkTokenWithheld.WithheldReason.SubmoduleRecursion(recursion.Keys),
        GitInvocation.TokenDecision.RemoteGroup group => new NetworkTokenWithheld.WithheldReason.RemoteGroup(group.Name),
        _ => null,
    };

    /// <summary>A copy whose network commands stop at <paramref name="deadline"/> (a <see cref="Stopwatch"/>
    /// timestamp, <see cref="NetworkDeadline"/>; one remote of a Fetch All, within the shared limit): each gets the
    /// time left when git starts, after the gate, and none starts once it passed (<see cref="GitErrorKind.Timeout"/>).</summary>
    internal GitOperations WithNetworkDeadline(long deadline) => new(this, deadline);

    /// <summary>The <see cref="Stopwatch"/> timestamp <paramref name="timeout"/> from now.</summary>
    internal static long NetworkDeadline(TimeSpan timeout) =>
        Stopwatch.GetTimestamp() + (long)(timeout.TotalSeconds * Stopwatch.Frequency);

    /// <summary>The time left before <paramref name="deadline"/> (negative once it passed).</summary>
    internal static TimeSpan TimeLeft(long deadline) => Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), deadline);

    /// <summary>
    /// The environment of a background network command to <paramref name="remote"/>: always the
    /// <see cref="GitInvocation.Access.BackgroundFetch"/> access with the user's own <paramref name="helpers"/>
    /// (<see cref="GitInvocation.CredentialHelpersAsync"/>, which throws <see cref="GitInvocation.BackgroundFetchError"/>
    /// before anything runs), <paramref name="profile"/>, and the tokens of <paramref name="credentials"/> the gate
    /// gives that remote (none off an account's host).
    /// </summary>
    internal static async Task<Dictionary<string, string>> BackgroundEnvironmentAsync(
        string remote, Profile? profile, IReadOnlyDictionary<string, string> @base,
        IReadOnlyList<GitInvocation.ConfigEntry> helpers, IReadOnlyList<GitCredential> credentials, GitRunner runner,
        string cwd, CancellationToken ct = default)
    {
        IReadOnlyList<GitCredential> matched = [];
        if (credentials.Count > 0
            && await GitInvocation.NetworkTokenAsync(
                new GitInvocation.NetworkTarget.Fetch([remote]), credentials, @base, runner, cwd, ct)
                .ConfigureAwait(false) is GitInvocation.TokenDecision.Attach attach)
        {
            matched = attach.Credentials;
        }

        return GitInvocation.Environment(profile, @base, GitInvocation.Access.BackgroundFetch(helpers), matched);
    }
}
