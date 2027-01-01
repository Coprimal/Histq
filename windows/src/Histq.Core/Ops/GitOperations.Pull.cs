// The pull family: pull the current branch's upstream (with git's own auto-stash when asked), pull a branch that is
// not checked out (merged or rebased in memory), fetch one ref into a new local branch (fetchRefspec), drop a remote
// branch's tracking ref once the remote no longer has it, and the files of a pull request diffed here. All run in the
// Rust core ("What goes to a remote" in histq_core.h; core/histq-core/src/ops/pull.rs), which checks the names, asks the
// token gate right before each git that goes to a remote, and checks every file that a merge or rebase can write for a
// folder link (a junction, which Git for Windows takes for a plain folder). Each takes the write lane once. None is
// journaled: a pull also fetched (UndoJournal.NotUndoable.Pull).
//
// The Swift side is GitOperations.swift. Here a pull never takes an auto-stash from the config, and directory renames are
// off (RepoRules).
namespace Histq.Core;

/// <summary>The cases of <see cref="PullRequestDiffError"/>.</summary>
public enum PullRequestDiffErrorKind
{
    /// <summary>A pull request from a fork: its branch is in another repository, which no remote fetches.</summary>
    FromFork,

    /// <summary>A pull request commit the fetch did not bring: a branch moved on the host since the pull request was
    /// read.</summary>
    Changed,

    /// <summary>The two commits have no merge base (<c>git merge-base</c> exits 1).</summary>
    NoCommonHistory,
}

/// <summary>Why <see cref="GitOperations.PullRequestFilesAsync"/> has no files to show. Equal when the kinds are
/// equal. Ported from GitOperations.swift at 888c259 (PullRequestDiffError 107-123).</summary>
public sealed class PullRequestDiffError(PullRequestDiffErrorKind kind)
    : Exception(MessageFor(kind)), IEquatable<PullRequestDiffError>
{
    public PullRequestDiffErrorKind Kind { get; } = kind;

    public bool Equals(PullRequestDiffError? other) => other is not null && Kind == other.Kind;

    public override bool Equals(object? obj) => Equals(obj as PullRequestDiffError);

    public override int GetHashCode() => Kind.GetHashCode();

    private static string MessageFor(PullRequestDiffErrorKind kind) => kind switch
    {
        PullRequestDiffErrorKind.FromFork => "Files of pull requests from forks are shown on the web",
        PullRequestDiffErrorKind.Changed => "The pull request changed on the host. Reload it to see its files.",
        _ => "These branches have no common history.",
    };
}

public sealed partial class GitOperations
{
    /// <summary>How a pull may end. The stored preference values are the Mac's (<c>fastForward</c>,
    /// <c>fastForwardOnly</c>, <c>rebase</c>).</summary>
    public enum PullMode
    {
        /// <summary>Fast-forward when possible, else a merge commit (<c>--ff --no-edit</c>).</summary>
        FastForward,

        /// <summary>Refuse unless a fast-forward is possible (<c>--ff-only</c>).</summary>
        FastForwardOnly,

        /// <summary>Rebase onto the fetched commit, from the fork point.</summary>
        Rebase,
    }

    /// <summary>What <see cref="PullAsync"/> did with an auto-stash that did not simply come back.</summary>
    public enum PullOutcome
    {
        /// <summary>Pulled; the local changes (if any were stashed) are back.</summary>
        Done,

        /// <summary>The merge or rebase stopped on conflicts; git holds the local changes until it is continued or
        /// aborted.</summary>
        AutostashPending,
    }

    /// <summary>Tests only: the git version <see cref="PullBranchAsync"/> checks instead of the runner's (an older git
    /// without running one).</summary>
    internal GitVersion? GitVersionOverride { get; init; }

    /// <summary>
    /// Pulls the current branch's upstream, in one lane: <c>fetch --end-of-options &lt;remote&gt;</c> through the gate
    /// (the branch's <c>branch.&lt;name&gt;.remote</c>; it marks the upstream for merge in FETCH_HEAD as <c>pull</c>
    /// does), then with the write environment and the repo's hooks as usual a <c>merge</c> of what it marks with the
    /// mode's flags (pull's own merge message), or for <see cref="PullMode.Rebase"/> what <c>pull --rebase</c> runs:
    /// <c>rebase --onto &lt;fetched&gt; &lt;fork point&gt;</c>, the fetched commit being FETCH_HEAD's for-merge one and
    /// the fork point <c>merge-base --fork-point @{upstream} HEAD</c> taken before the fetch, else the fetched commit
    /// itself. A detached HEAD or a branch without an upstream remote throws before any fetch, as does a file the merge
    /// or rebase writes below a link (<see cref="GitOperationErrorKind.PathInsideLink"/>, after the fetch). A strategy or
    /// a strategy option of the config is refused as <see cref="MergeAsync(string, MergeMode?, CancellationToken)"/> does.
    /// <paramref name="autostash"/> adds git's <c>--autostash</c> (git stashes the local changes and puts them back
    /// after; the changed files are checked for links too). git exits 0 even when putting them back conflicts and keeps
    /// them in <c>refs/stash</c>: a new stash top throws <see cref="GitErrorKind.AutostashKept"/>. A merge or rebase that
    /// stops on conflicts keeps them in <c>MERGE_AUTOSTASH</c> / <c>rebase-*/autostash</c> instead and puts them back on
    /// continue or abort: that returns <see cref="PullOutcome.AutostashPending"/> (the conflict is not thrown), unless
    /// an auto-stash was already pending from an earlier stopped pull. Without it git never stashes, whatever
    /// <c>rebase.autoStash</c> / <c>merge.autoStash</c> say. Not journaled (<see cref="UndoJournal.NotUndoable.Pull"/>).
    /// </summary>
    public Task<PullOutcome> PullAsync(PullMode mode, bool autostash = false, CancellationToken ct = default) =>
        WriteOpAsync(
            "pull.run",
            OnRemote(new() { ["mode"] = Name(mode), ["autostash"] = autostash, ["plain_pull"] = false }),
            static reply => reply.Decode<Pulled>().Outcome == "autostash_pending"
                ? PullOutcome.AutostashPending : PullOutcome.Done,
            ct);

    private sealed record Pulled(string Outcome);

    /// <summary>
    /// Pulls <paramref name="remoteBranch"/> of <paramref name="remote"/> into the local <paramref name="branch"/>
    /// without checking it out (no worktree may have it checked out), in one lane: <c>fetch &lt;remote&gt;
    /// refs/heads/&lt;remoteBranch&gt;</c> through the gate (the tracking ref moves as a fetch moves it), then the fetched
    /// commit (FETCH_HEAD's: a refspec may not map the tracking ref) against the branch. Up to date: nothing more. Only
    /// behind: the branch moves to it, whatever <paramref name="mode"/>. Diverged: <see cref="PullMode.FastForwardOnly"/>
    /// throws <see cref="GitErrorKind.NonFastForward"/>; <see cref="PullMode.FastForward"/> writes the merge in memory
    /// (<c>merge-tree --write-tree</c>, git 2.38) and commits it with pull's message (<c>fmt-merge-msg</c> of FETCH_HEAD),
    /// the fetched commit as second parent, signed as a commit is; <see cref="PullMode.Rebase"/> replays the branch's own
    /// commits onto it in memory (<c>replay</c>, git 2.44, which drops those already upstream). The branch moves last
    /// (<c>update-ref &lt;new&gt; &lt;old&gt;</c>), so whatever stops before leaves it as it was. No hook runs, no
    /// worktree file is written. Throws <see cref="GitOperationErrorKind.PullWouldConflict"/> on conflicts and
    /// <see cref="GitOperationErrorKind.PullNeedsCheckout"/> when it cannot be done in memory (an older git, merge
    /// commits to rebase, or a rebase where commits are signed, which <c>replay</c> cannot do), both with nothing changed
    /// but the fetch; <see cref="GitErrorKind.Other"/> before the fetch when a worktree has the branch checked out. The
    /// remote is checked as <see cref="FetchAsync"/> checks it, the names as <see cref="ValidateBranchNameAsync"/>.
    /// </summary>
    public Task PullBranchAsync(
        string branch, string remote, string remoteBranch, PullMode mode, CancellationToken ct = default) =>
        WriteOpAsync(
            "pull.branch",
            OnRemote(new()
            {
                ["branch"] = branch,
                ["remote"] = remote,
                ["remote_branch"] = remoteBranch,
                ["mode"] = Name(mode),
                ["git_version"] = (GitVersionOverride ?? Runner.Version) is { } version
                    ? new[] { version.Major, version.Minor, version.Patch } : null,
            }), ct);

    /// <summary>
    /// Fetches one ref of <paramref name="remote"/> into a local branch, never forced, in one lane through the gate:
    /// <paramref name="refspec"/> is <c>&lt;ref&gt;:&lt;branch&gt;</c>, e.g. <c>pull/12/head:pr/12</c> (a pull request's
    /// head). The ref is taken under <c>refs/</c> (<c>refs/pull/12/head</c>) and the branch under <c>refs/heads/</c>;
    /// neither may start with <c>-</c> or <c>+</c>, the refspec holds no whitespace and exactly one <c>:</c>, the ref
    /// must pass <c>git check-ref-format</c> (no pattern) and the branch <see cref="ValidateBranchNameAsync"/>, else
    /// <see cref="GitOperationErrorKind.InvalidRefspec"/> / <see cref="GitOperationErrorKind.InvalidBranchName"/>. The
    /// remote is checked as <see cref="FetchAsync"/> checks it. An existing branch is only fast-forwarded (git refuses
    /// anything else, and a branch checked out anywhere).
    /// </summary>
    public Task FetchRefspecAsync(string remote, string refspec, CancellationToken ct = default) =>
        WriteOpAsync("fetch.refspec", OnRemote(new() { ["remote"] = remote, ["refspec"] = refspec }), ct);

    /// <summary>
    /// After a pull request of <paramref name="branch"/> was merged on the host: asks <paramref name="remote"/> whether
    /// it still has <paramref name="branch"/> (<c>ls-remote</c> of <c>refs/heads/&lt;branch&gt;</c>, through the gate
    /// like a fetch of that remote) and, when it does not, deletes that branch's remote-tracking ref
    /// <c>refs/remotes/&lt;remote&gt;/&lt;branch&gt;</c> alone, whatever the prune setting; in one lane. True when it
    /// deleted it; false when the remote still has the branch or there was no such ref. The remote is checked as
    /// <see cref="FetchAsync"/> checks it, the branch as <see cref="ValidateBranchNameAsync"/>.
    /// </summary>
    public Task<bool> PruneRemoteBranchIfDeletedAsync(string remote, string branch, CancellationToken ct = default) =>
        WriteOpAsync(
            "fetch.prune_branch", OnRemote(new() { ["remote"] = remote, ["branch"] = branch }),
            static reply => reply.Decode<PrunedBranch>().Pruned, ct);

    private sealed record PrunedBranch(bool Pruned);

    /// <summary>
    /// The files of a pull request whose host has no diff API, diffed here, in one lane: <paramref name="remote"/>'s
    /// branches <paramref name="sourceBranch"/> and <paramref name="targetBranch"/> are fetched through the gate with an
    /// empty refmap, no tags, no FETCH_HEAD and no submodule, so the objects arrive and no ref or FETCH_HEAD changes (a
    /// stale tracking ref stays stale). Then <paramref name="sourceCommit"/> is diffed against its merge base with
    /// <paramref name="targetCommit"/>, as the host does (a conflicting pull request too), each file read by
    /// <see cref="HostedPullRequestFile.FromDiff"/>. The diff takes <c>--submodule=short</c>: a global
    /// <c>diff.submodule=log|diff</c> would put <c>Submodule ...</c> lines in the patches. Throws
    /// <see cref="PullRequestDiffErrorKind.FromFork"/> before any git for a pull request from a fork,
    /// <see cref="PullRequestDiffErrorKind.Changed"/> when either commit is still missing after the fetch,
    /// <see cref="PullRequestDiffErrorKind.NoCommonHistory"/> when they have no merge base, and
    /// <see cref="GitOperationError"/> for a commit that is not 40 or 64 hex digits, a remote <c>git remote</c> does not
    /// list or a branch name <see cref="ValidateBranchNameAsync"/> refuses.
    /// </summary>
    public async Task<IReadOnlyList<HostedPullRequestFile>> PullRequestFilesAsync(
        string remote, string sourceBranch, string targetBranch, string sourceCommit, string targetCommit, bool fromFork,
        CancellationToken ct = default)
    {
        if (fromFork)
        {
            throw new PullRequestDiffError(PullRequestDiffErrorKind.FromFork);
        }

        return await WriteOpAsync(
            "fetch.pull_request",
            OnRemote(new()
            {
                ["remote"] = remote,
                ["source_branch"] = sourceBranch,
                ["target_branch"] = targetBranch,
                ["source_commit"] = sourceCommit,
                ["target_commit"] = targetCommit,
            }),
            static reply => HostedPullRequestFile.FromDiff(reply.Bytes.ToArray()), ct).ConfigureAwait(false);
    }

    /// <summary><c>MODE</c> of a pull in histq_core.h.</summary>
    private static string Name(PullMode mode) => mode switch
    {
        PullMode.FastForwardOnly => "fast_forward_only",
        PullMode.Rebase => "rebase",
        _ => "fast_forward",
    };
}
