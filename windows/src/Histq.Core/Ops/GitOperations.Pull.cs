// The pull family: pull the current branch's upstream (with git's own auto-stash when asked), pull a branch that is
// not checked out (merged or rebased in memory), fetch one ref into a new local branch (fetchRefspec), drop a remote
// branch's tracking ref once the remote no longer has it, and the files of a pull request diffed here. Each public
// operation takes the runner's write lane exactly once (a lane body only calls ExecAsync and NetworkExecAsync, never a
// public operation). None is journaled: a pull also fetched (UndoJournal.NotUndoable.Pull); what a stopped pull's
// auto-stash does next is handled by the JournaledAsync of the later commit, reset, checkout or stash.
//
// Pull always fetches on its own first (`fetch <upstream remote>` through NetworkExecAsync, so only the fetch can carry
// a token) and then merges or rebases FETCH_HEAD with the write environment, as the Mac's token path does, also where
// the Mac runs one `git pull` (no token): so the lane checks every file the merge or rebase writes for a folder link (a
// junction, which Git for Windows takes for a plain folder) before git writes: a merge `HEAD <fetched>` for each commit
// FETCH_HEAD marks for merge, a rebase what RequireRebaseOntoInsideAsync lists plus every commit after the fork point,
// and with the auto-stash also the changed files git stashes and puts back (RequireChangesInsideAsync). Without the
// auto-stash, git's own (`rebase.autoStash`, `merge.autoStash`) stays off (NoAutostash), and directory rename detection
// is off for every merge and rebase here (NoDirectoryRenames, see GitOperations.History.cs).
//
// Safety: a remote name must be one `git remote` lists (and not start with `-`), checked before the lane as Fetch
// checks it (the Mac checks only its form); branch names pass ValidateBranchNameAsync, a fetchRefspec source ref passes
// `git check-ref-format`, pull request commits must be 40 or 64 hex digits, and every id read from git or FETCH_HEAD is
// checked by IsObjectID before it becomes an argument. Names go after `--end-of-options`.
//
// Ported from GitOperations.swift at 888c259 (PullRequestDiffError 107-123, PullMode 127-135,
// pruneRemoteBranchIfDeleted 433-457, fetchRefspec 650-678, pullBranch, commitID, mergeInMemory and rebaseInMemory
// 679-808, pullRequestFiles 809-861, pull, PullOutcome, mergeCandidates, forkPoint and upstreamRemote 862-955; the
// auto-stash reads 1623-1679). Deviations: pull always splits the fetch from the merge or rebase (above), reads the
// upstream remote itself and refuses a detached HEAD or a branch without one with git's own words before any fetch;
// the rebase also checks the commits after the fork point; directory renames are off.
using System.Text;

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

    /// <summary>Tests only: the git version <see cref="PullBranchAsync"/> checks instead of asking <c>git version</c>
    /// (an older git without running one). Null asks git.</summary>
    internal GitVersion? GitVersionOverride { get; init; }

    /// <summary>
    /// Pulls the current branch's upstream, in one lane: <c>fetch --end-of-options &lt;remote&gt;</c> through the gate
    /// (the branch's <c>branch.&lt;name&gt;.remote</c>; it marks the upstream for merge in FETCH_HEAD as <c>pull</c>
    /// does), then with the write environment and the repo's hooks as usual <c>merge FETCH_HEAD</c> with the mode's
    /// flags (pull's own merge message), or for <see cref="PullMode.Rebase"/> what <c>pull --rebase</c> runs:
    /// <c>rebase --onto &lt;fetched&gt; &lt;fork point&gt;</c>, the fetched commit being FETCH_HEAD's for-merge one and
    /// the fork point <c>merge-base --fork-point @{upstream} HEAD</c> taken before the fetch, else the fetched commit
    /// itself. A detached HEAD or a branch without an upstream remote throws before any fetch, as does a file the merge
    /// or rebase writes below a link (<see cref="GitOperationErrorKind.PathInsideLink"/>, after the fetch).
    /// <paramref name="autostash"/> adds git's <c>--autostash</c> (git stashes the local changes and puts them back
    /// after; the changed files are checked for links too). git exits 0 even when putting them back conflicts and keeps
    /// them in <c>refs/stash</c>: a new stash top throws <see cref="GitErrorKind.AutostashKept"/>. A merge or rebase that
    /// stops on conflicts keeps them in <c>MERGE_AUTOSTASH</c> / <c>rebase-*/autostash</c> instead and puts them back on
    /// continue or abort: that returns <see cref="PullOutcome.AutostashPending"/> (the conflict is not thrown), unless
    /// an auto-stash was already pending from an earlier stopped pull. Without it git never stashes, whatever
    /// <c>rebase.autoStash</c> / <c>merge.autoStash</c> say. Not journaled (<see cref="UndoJournal.NotUndoable.Pull"/>).
    /// </summary>
    public Task<PullOutcome> PullAsync(PullMode mode, bool autostash = false, CancellationToken ct = default) =>
        LaneAsync(async ops =>
        {
            var top = autostash ? await ops.StashTopAsync().ConfigureAwait(false) : null;
            // One already there belongs to an earlier stopped pull: this one's failure is its own.
            var pending = autostash && await ops.AutostashPendingAsync().ConfigureAwait(false);
            try
            {
                await ops.PullInLaneAsync(mode, autostash).ConfigureAwait(false);
            }
            catch (Exception) when (autostash)
            {
                if (await ops.StashTopAsync().ConfigureAwait(false) is { } now && now != top)
                {
                    throw GitError.AutostashKept(now);
                }

                if (pending || !await ops.AutostashPendingAsync().ConfigureAwait(false))
                {
                    throw;
                }

                return PullOutcome.AutostashPending;
            }

            if (autostash && await ops.StashTopAsync().ConfigureAwait(false) is { } after && after != top)
            {
                throw GitError.AutostashKept(after);
            }

            return PullOutcome.Done;
        }, ct);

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
    public async Task PullBranchAsync(
        string branch, string remote, string remoteBranch, PullMode mode, CancellationToken ct = default)
    {
        await RequireRemoteAsync(remote, ct).ConfigureAwait(false);
        await ValidateBranchNameAsync(branch).ConfigureAwait(false);
        await ValidateBranchNameAsync(remoteBranch).ConfigureAwait(false);
        var reference = "refs/heads/" + branch;
        await LaneAsync(async ops =>
        {
            const string worktreePrefix = "worktree ";
            var worktrees = (await ops.ExecAsync(["worktree", "list", "--porcelain", "-z"]).ConfigureAwait(false)).Text;
            string? path = null;
            foreach (var line in worktrees.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.StartsWith(worktreePrefix, StringComparison.Ordinal))
                {
                    path = line[worktreePrefix.Length..];
                }

                if (line == "branch " + reference)
                {
                    throw GitError.Other(1, $"{branch} is checked out in {path ?? "a worktree"}. Pull it there.");
                }
            }

            // As `pull`, before the fetch moves the tracking ref.
            var forkPoint = mode == PullMode.Rebase ? await ops.ForkPointAsync(branch).ConfigureAwait(false) : null;
            await ops.NetworkExecAsync(
                ["fetch", "--end-of-options", remote, "refs/heads/" + remoteBranch],
                new GitInvocation.NetworkTarget.Fetch([remote])).ConfigureAwait(false);
            var fetched = await ops.CommitIDAsync("FETCH_HEAD").ConfigureAwait(false);
            var local = await ops.CommitIDAsync(reference).ConfigureAwait(false);
            if (await ops.IsAncestorInLaneAsync(fetched, local).ConfigureAwait(false))
            {
                return;
            }

            var tracking = $"{remote}/{remoteBranch}";
            var updated = fetched;
            var reflog = "pull: fast-forward";
            if (!await ops.IsAncestorInLaneAsync(local, fetched).ConfigureAwait(false))
            {
                var version = ops.GitVersionOverride
                    ?? GitVersion.Parse((await ops.ExecAsync(["version"]).ConfigureAwait(false)).Text)
                    ?? new GitVersion(0, 0);
                switch (mode)
                {
                    case PullMode.FastForwardOnly:
                        throw GitError.NonFastForward(1,
                            $"{branch} and {tracking} have diverged, so {branch} cannot be fast-forwarded.");
                    case PullMode.FastForward:
                        if (version < new GitVersion(2, 38))
                        {
                            throw GitOperationError.PullNeedsCheckout(
                                branch, $"git {version} cannot merge without a checkout (2.38 or later can)");
                        }

                        updated = await ops.MergeInMemoryAsync(branch, local, fetched, tracking).ConfigureAwait(false);
                        reflog = $"pull: merge {tracking}";
                        break;
                    default:
                        if (version < new GitVersion(2, 44))
                        {
                            throw GitOperationError.PullNeedsCheckout(
                                branch, $"git {version} cannot rebase without a checkout (2.44 or later can)");
                        }

                        updated = await ops.RebaseInMemoryAsync(branch, reference, fetched, forkPoint ?? fetched)
                            .ConfigureAwait(false);
                        reflog = $"pull: rebase onto {tracking}";
                        break;
                }
            }

            await ops.ExecAsync(["update-ref", "-m", reflog, reference, updated, local]).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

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
    public async Task FetchRefspecAsync(string remote, string refspec, CancellationToken ct = default)
    {
        var parts = refspec.Split(':');
        if (parts.Length != 2 || parts[0].StartsWith('-') || parts[0].StartsWith('+') || parts[1].StartsWith('+')
            || refspec.Any(char.IsWhiteSpace))
        {
            throw new GitOperationError(GitOperationErrorKind.InvalidRefspec, refspec);
        }

        var (source, branch) = (parts[0], parts[1]);
        var sourceRef = source.StartsWith("refs/", StringComparison.Ordinal) ? source : "refs/" + source;
        if (source.Length == 0 || !await CheckRefFormatAsync(sourceRef).ConfigureAwait(false))
        {
            throw new GitOperationError(GitOperationErrorKind.InvalidRefspec, refspec);
        }

        await RequireRemoteAsync(remote, ct).ConfigureAwait(false);
        await ValidateBranchNameAsync(branch).ConfigureAwait(false);
        await LaneAsync(ops => ops.NetworkExecAsync(
            ["fetch", "--end-of-options", remote, $"{sourceRef}:refs/heads/{branch}"],
            new GitInvocation.NetworkTarget.Fetch([remote])), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// After a pull request of <paramref name="branch"/> was merged on the host: asks <paramref name="remote"/> whether
    /// it still has <paramref name="branch"/> (<c>ls-remote</c> of <c>refs/heads/&lt;branch&gt;</c>, through the gate
    /// like a fetch of that remote) and, when it does not, deletes that branch's remote-tracking ref
    /// <c>refs/remotes/&lt;remote&gt;/&lt;branch&gt;</c> alone, whatever the prune setting; in one lane. True when it
    /// deleted it; false when the remote still has the branch or there was no such ref. The remote is checked as
    /// <see cref="FetchAsync"/> checks it, the branch as <see cref="ValidateBranchNameAsync"/>.
    /// </summary>
    public async Task<bool> PruneRemoteBranchIfDeletedAsync(string remote, string branch, CancellationToken ct = default)
    {
        await RequireRemoteAsync(remote, ct).ConfigureAwait(false);
        await ValidateBranchNameAsync(branch).ConfigureAwait(false);
        return await LaneAsync(async ops =>
        {
            var listed = await ops.NetworkExecAsync(
                ["ls-remote", "--end-of-options", remote, "refs/heads/" + branch],
                new GitInvocation.NetworkTarget.Fetch([remote]), isAsked: false).ConfigureAwait(false);
            // `<oid> TAB refs/heads/<branch>`: only an exact match counts (a pattern would also match `x/<branch>`).
            var stillThere = listed.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Any(line => line.EndsWith("\trefs/heads/" + branch, StringComparison.Ordinal));
            var tracking = $"refs/remotes/{remote}/{branch}";
            if (stillThere
                || (await ops.ExecAsync(["rev-parse", "--verify", "--quiet", "--end-of-options", tracking],
                    allowedExitCodes: [0, 1]).ConfigureAwait(false)).ExitCode != 0)
            {
                return false;
            }

            await ops.ExecAsync(["update-ref", "-d", "--end-of-options", tracking]).ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);
    }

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

        foreach (var sha in new[] { sourceCommit, targetCommit })
        {
            if (sha.Length is not (40 or 64) || !IsObjectID(sha))
            {
                throw new GitOperationError(GitOperationErrorKind.InvalidObjectID, sha);
            }
        }

        await RequireRemoteAsync(remote, ct).ConfigureAwait(false);
        await ValidateBranchNameAsync(sourceBranch).ConfigureAwait(false);
        await ValidateBranchNameAsync(targetBranch).ConfigureAwait(false);
        return await LaneAsync<IReadOnlyList<HostedPullRequestFile>>(async ops =>
        {
            await ops.NetworkExecAsync(
                ["fetch", "--refmap=", "--no-tags", "--no-write-fetch-head", "--no-recurse-submodules",
                 "--end-of-options", remote, "refs/heads/" + sourceBranch, "refs/heads/" + targetBranch],
                new GitInvocation.NetworkTarget.Fetch([remote]), isAsked: false).ConfigureAwait(false);
            foreach (var sha in new[] { sourceCommit, targetCommit })
            {
                // `^{commit}`: a bare full-length id passes `--verify` even when its object is missing.
                var found = await ops.ExecAsync(
                    ["rev-parse", "--verify", "--quiet", "--end-of-options", sha + "^{commit}"], allowedExitCodes: [0, 1])
                    .ConfigureAwait(false);
                if (found.ExitCode != 0)
                {
                    throw new PullRequestDiffError(PullRequestDiffErrorKind.Changed);
                }
            }

            var mergeBase = await ops.ExecAsync(
                ["merge-base", "--end-of-options", targetCommit, sourceCommit], allowedExitCodes: [0, 1])
                .ConfigureAwait(false);
            if (mergeBase.ExitCode != 0)
            {
                throw new PullRequestDiffError(PullRequestDiffErrorKind.NoCommonHistory);
            }

            var arguments = DiffReader.CompareArguments(mergeBase.Text.Trim(), sourceCommit, [], null);
            var options = arguments.IndexOf("--end-of-options");
            if (options >= 0)
            {
                arguments.Insert(options, "--submodule=short");
            }

            var diff = await ops.ExecAsync(arguments).ConfigureAwait(false);
            return HostedPullRequestFile.FromDiff(diff.Stdout);
        }, ct).ConfigureAwait(false);
    }

    // Helpers (inside the lane).

    /// <summary>The fetch, the link checks and the merge or rebase of <see cref="PullAsync"/>; the caller handles the
    /// auto-stash outcome.</summary>
    private async Task PullInLaneAsync(PullMode mode, bool autostash)
    {
        var remote = await UpstreamRemoteAsync().ConfigureAwait(false);
        // `branch.<name>.remote` is the repo's own (untrusted) config: a URL, a path or an option never reaches the fetch.
        await RequireRemoteAsync(remote, CancellationToken.None).ConfigureAwait(false);
        // A git dir on a share is refused here, before the fetch, so FETCH_HEAD is never read from one (no fallback).
        await GitPathsAsync(["FETCH_HEAD"]).ConfigureAwait(false);
        // As `pull`, before the fetch moves the tracking ref; null without one or without a fork point.
        var forkPoint = mode == PullMode.Rebase ? await ForkPointAsync().ConfigureAwait(false) : null;
        await NetworkExecAsync(["fetch", "--end-of-options", remote], new GitInvocation.NetworkTarget.Fetch([remote]))
            .ConfigureAwait(false);
        var candidates = await MergeCandidatesAsync().ConfigureAwait(false);
        string[] auto = autostash ? ["--autostash"] : [];
        string[] config = autostash ? [.. NoDirectoryRenames] : [.. NoAutostash, .. NoDirectoryRenames];
        if (mode == PullMode.Rebase)
        {
            if (candidates.Count != 1)
            {
                throw GitError.Other(1, "Cannot rebase onto multiple branches.");
            }

            await RequirePlainStrategyAsync().ConfigureAwait(false);
            var fetched = candidates[0];
            await RequireRebaseOntoInsideAsync(fetched).ConfigureAwait(false);
            if (forkPoint is not null)
            {
                // The replayed commits are `<fork point>..HEAD`, which may start before the merge base.
                await RequireCommitsInsideAsync(forkPoint, "HEAD").ConfigureAwait(false);
            }

            if (autostash)
            {
                await RequireChangesInsideAsync().ConfigureAwait(false);
            }

            await ExecAsync([.. config, "rebase", .. auto, "--onto", fetched, "--end-of-options", forkPoint ?? fetched])
                .ConfigureAwait(false);
            return;
        }

        // `merge FETCH_HEAD` merges every commit FETCH_HEAD marks for merge.
        foreach (var candidate in candidates)
        {
            await RequireDiffInsideAsync("HEAD", candidate).ConfigureAwait(false);
        }

        if (autostash)
        {
            await RequireChangesInsideAsync().ConfigureAwait(false);
        }

        string[] flags = mode == PullMode.FastForward ? ["--ff", "--no-edit"] : ["--ff-only"];
        await ExecAsync([.. config, "merge", .. auto, .. flags, "FETCH_HEAD"]).ConfigureAwait(false);
    }

    /// <summary>The remote <see cref="PullAsync"/> fetches from: <c>branch.&lt;current branch&gt;.remote</c>. Throws
    /// <see cref="GitErrorKind.Other"/> with git's own words on a detached HEAD or without one.</summary>
    private async Task<string> UpstreamRemoteAsync()
    {
        // The full name: `--short` prints `heads/<name>` when a tag has the branch's name.
        const string heads = "refs/heads/";
        var head = await ExecAsync(["symbolic-ref", "-q", "HEAD"], allowedExitCodes: [0, 1]).ConfigureAwait(false);
        var reference = head.Text.TrimEnd('\r', '\n');
        if (head.ExitCode != 0 || !reference.StartsWith(heads, StringComparison.Ordinal) || reference.Length == heads.Length)
        {
            throw GitError.Other(1, "You are not currently on a branch.");
        }

        var branch = reference[heads.Length..];

        var remote = await ExecAsync(["config", "--get", $"branch.{branch}.remote"], allowedExitCodes: [0, 1])
            .ConfigureAwait(false);
        var name = remote.Text.TrimEnd('\r', '\n');
        return remote.ExitCode == 0 && name.Length > 0
            ? name
            : throw GitError.Other(1, "There is no tracking information for the current branch.");
    }

    /// <summary>The object ids the fetch marked for merge in FETCH_HEAD. Fails as <c>git pull</c> does when there is
    /// none (the upstream branch was deleted on the remote, or no <c>branch.&lt;name&gt;.merge</c>).</summary>
    private async Task<IReadOnlyList<string>> MergeCandidatesAsync()
    {
        var path = (await GitPathsAsync(["FETCH_HEAD"]).ConfigureAwait(false))[0];
        // `<oid>\t<empty or not-for-merge>\t<description>` per line.
        var candidates = (ReadFile(path) ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Split('\t'))
            .Where(fields => fields.Length >= 2 && fields[1].Length == 0 && IsObjectID(fields[0]))
            .Select(fields => fields[0])
            .ToList();
        return candidates.Count > 0
            ? candidates
            : throw GitError.Other(1,
                "Your configuration specifies a branch to merge from the remote, but no such ref was fetched.");
    }

    /// <summary><c>merge-base --fork-point @{upstream} HEAD</c> (with <paramref name="branch"/>: its upstream and it),
    /// as <c>pull --rebase</c> computes it; null when the upstream is not a tracking ref (git cannot resolve
    /// <c>@{upstream}</c>) or has no fork point, and the pull then rebases from the fetched commit too.</summary>
    private async Task<string?> ForkPointAsync(string? branch = null)
    {
        var upstream = branch is null ? "@{upstream}" : branch + "@{upstream}";
        try
        {
            var result = await ExecAsync(
                ["merge-base", "--fork-point", upstream, branch is null ? "HEAD" : "refs/heads/" + branch],
                allowedExitCodes: [0, 1, 128]).ConfigureAwait(false);
            var text = result.Text.TrimEnd('\r', '\n');
            return result.ExitCode == 0 && IsObjectID(text) ? text : null;
        }
        catch (GitError)
        {
            return null;
        }
    }

    /// <summary><paramref name="revision"/>'s commit id.</summary>
    private async Task<string> CommitIDAsync(string revision) =>
        (await ExecAsync(["rev-parse", "--verify", "--end-of-options", revision + "^{commit}"]).ConfigureAwait(false))
        .Text.Trim();

    /// <summary>Whether <paramref name="ancestor"/> is an ancestor of (or the same commit as)
    /// <paramref name="descendant"/>.</summary>
    private async Task<bool> IsAncestorInLaneAsync(string ancestor, string descendant) =>
        (await ExecAsync(["merge-base", "--is-ancestor", "--end-of-options", ancestor, descendant], allowedExitCodes: [0, 1])
            .ConfigureAwait(false)).ExitCode == 0;

    /// <summary><see cref="PullBranchAsync"/>'s merge of <paramref name="fetched"/> into <paramref name="branch"/> at
    /// <paramref name="local"/>, written without a working tree: the merge commit's id. Its message is
    /// <c>fmt-merge-msg</c>'s of FETCH_HEAD, as pull's ("Merge branch 'x' of &lt;url&gt; into y"), else one naming
    /// <paramref name="tracking"/>.</summary>
    private async Task<string> MergeInMemoryAsync(string branch, string local, string fetched, string tracking)
    {
        var merged = await ExecAsync(["merge-tree", "--write-tree", "--name-only", "-z", local, fetched],
            allowedExitCodes: [0, 1]).ConfigureAwait(false);
        // `<tree>\0<conflicted path>\0...\0\0<messages>`.
        var fields = merged.Text.Split('\0');
        if (merged.ExitCode != 0)
        {
            throw GitOperationError.PullWouldConflict(
                branch, fields.Skip(1).TakeWhile(path => path.Length > 0).Distinct(StringComparer.Ordinal).ToList());
        }

        var tree = fields[0].TrimEnd('\r', '\n');
        if (!IsObjectID(tree))
        {
            throw GitError.Other(1, "git merge-tree did not write a tree.");
        }

        var message = "";
        if (ReadBytes((await GitPathsAsync(["FETCH_HEAD"]).ConfigureAwait(false))[0]) is { } fetchHead)
        {
            try
            {
                message = (await ExecAsync(["fmt-merge-msg", "--into-name", branch], fetchHead).ConfigureAwait(false)).Text;
            }
            catch (GitError)
            {
                message = "";
            }
        }

        if (string.IsNullOrWhiteSpace(message))
        {
            message = $"Merge remote-tracking branch '{tracking}' into {branch}\n";
        }

        var signing = await ProfileSigningFlagsAsync(CommitSigning.ProfileDefault).ConfigureAwait(false);
        return (await ExecAsync(["commit-tree", .. signing, "-p", local, "-p", fetched, "-F", "-", tree],
            Encoding.UTF8.GetBytes(message)).ConfigureAwait(false)).Text.Trim();
    }

    /// <summary><see cref="PullBranchAsync"/>'s rebase of <paramref name="reference"/>'s commits after
    /// <paramref name="from"/> (the fork point, as <c>pull --rebase</c>'s) onto <paramref name="fetched"/>, written
    /// without a working tree: the new tip.</summary>
    private async Task<string> RebaseInMemoryAsync(string branch, string reference, string fetched, string from)
    {
        if ((await ProfileSigningFlagsAsync(CommitSigning.ProfileDefault).ConfigureAwait(false)).Length > 0)
        {
            throw GitOperationError.PullNeedsCheckout(
                branch, "commits are signed here, and only a checked-out rebase signs them");
        }

        // `print`: the ref update comes on stdout (an older replay's only way) and `update-ref` makes it here.
        var result = await ExecAsync(
            ["-c", "replay.refAction=print", "replay", "--onto", fetched, $"{from}..{reference}"],
            allowedExitCodes: Enumerable.Range(0, 256).ToArray()).ConfigureAwait(false);
        switch (result.ExitCode)
        {
            case 0:
                break;
            case 1:
                throw GitOperationError.PullWouldConflict(branch, []);
            default:
                var reason = result.StderrTail.Trim().Replace("fatal: ", "", StringComparison.Ordinal);
                throw GitOperationError.PullNeedsCheckout(branch, reason.Length == 0 ? "git replay failed" : reason);
        }

        // `update <ref> <new> <old>`.
        foreach (var line in result.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 4 && words[0] == "update" && words[1] == reference && IsObjectID(words[2]))
            {
                return words[2];
            }
        }

        throw GitOperationError.PullNeedsCheckout(branch, $"git replay did not rebase {branch}");
    }

    /// <summary>The text of the git-dir file at <paramref name="path"/>; null when it cannot be read.</summary>
    private static string? ReadFile(string path) => ReadBytes(path) is { } bytes ? Encoding.UTF8.GetString(bytes) : null;

    /// <summary>The bytes of the git-dir file at <paramref name="path"/>; null when it cannot be read.</summary>
    private static byte[]? ReadBytes(string path)
    {
        try
        {
            return File.ReadAllBytes(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
