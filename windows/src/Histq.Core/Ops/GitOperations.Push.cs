// The push family: push a branch (with an upstream or a lease), push --mirror, push a tag, and delete or rename a
// branch or tag on a remote. Each public operation takes the runner's write lane exactly once (a lane body only calls
// NetworkExecAsync, never a public operation); rename's two pushes share one lane. A push changes the remote, not the
// worktree, so nothing here is journaled (UndoJournal.NotUndoable says why).
//
// Safety: a remote name must be one `git remote` lists (and not start with `-`), checked before the lane as Fetch
// checks it; every branch and tag name passes ValidateBranchNameAsync or ValidateTagNameAsync (existing names too, as
// in GitOperations.Refs.cs), so no name brings a `:` or an option into the refspec; a lease's sha must be an object id
// (IsObjectID) before git runs. The remote goes after `--end-of-options`, the refspecs are built here. The token gate
// decides per command (NetworkExecAsync with NetworkTarget.Push): a push with a token runs the repo's pre-push hook
// only through the wrapper, which hides the token from it.
//
// Ported from GitOperations.swift at 888c259 (push with forceWithLease, pushMirror and the private push through
// networkExec(.push) 950-982, renameRemoteBranch and deleteRemoteBranch 1013-1029, pushTag and deleteRemoteTag
// 1697-1708, isObjectID 1809). Deviations: the remote name is checked against `git remote` (the Mac passes it as
// given), and the existing branch and tag names are validated too (the Mac checks only rename's new name and the
// deleted tag).
namespace Histq.Core;

public sealed partial class GitOperations
{
    /// <summary>
    /// Pushes the local <paramref name="branch"/> to <paramref name="remoteBranch"/> (null: the same name) on
    /// <paramref name="remote"/> (<c>push [-u] [--force-with-lease=refs/heads/&lt;target&gt;:&lt;sha&gt;]
    /// --end-of-options &lt;remote&gt; refs/heads/&lt;branch&gt;:refs/heads/&lt;target&gt;</c>), in one lane through the
    /// gate. <paramref name="setUpstream"/> adds <c>-u</c>. <paramref name="forceWithLease"/> is the sha the remote
    /// branch must still have, else git refuses the push (<see cref="GitErrorKind.NonFastForward"/>); one that is not a
    /// full object id (40 or 64 hex digits) is refused before git runs
    /// (<see cref="GitOperationErrorKind.InvalidObjectID"/>). The names are checked as
    /// <see cref="ValidateBranchNameAsync"/> checks them, the remote as <see cref="FetchAsync"/> checks it.
    /// </summary>
    public async Task PushAsync(
        string branch, string remote, string? remoteBranch = null, bool setUpstream = false,
        string? forceWithLease = null, CancellationToken ct = default)
    {
        if (forceWithLease is not null && !IsFullObjectID(forceWithLease))
        {
            throw new GitOperationError(GitOperationErrorKind.InvalidObjectID, forceWithLease);
        }

        var targetName = remoteBranch ?? branch;
        await ValidateBranchNameAsync(branch).ConfigureAwait(false);
        if (targetName != branch)
        {
            await ValidateBranchNameAsync(targetName).ConfigureAwait(false);
        }

        var target = "refs/heads/" + targetName;
        List<string> args = ["push"];
        if (setUpstream)
        {
            args.Add("-u");
        }

        if (forceWithLease is not null)
        {
            args.Add($"--force-with-lease={target}:{forceWithLease}");
        }

        await PushInLaneAsync([.. args, "--end-of-options", remote, $"refs/heads/{branch}:{target}"], remote, ct)
            .ConfigureAwait(false);
    }

    /// <summary>Mirrors every ref to <paramref name="remote"/> (<c>push --mirror</c>: deletes the remote refs missing
    /// here), in one lane through the gate. The caller confirms first.</summary>
    public Task PushMirrorAsync(string remote, CancellationToken ct = default) =>
        PushInLaneAsync(["push", "--mirror", "--end-of-options", remote], remote, ct);

    /// <summary>Pushes the tag <paramref name="name"/> to <paramref name="remote"/>
    /// (<c>refs/tags/&lt;name&gt;:refs/tags/&lt;name&gt;</c>), in one lane through the gate.</summary>
    public async Task PushTagAsync(string name, string remote, CancellationToken ct = default)
    {
        await ValidateTagNameAsync(name).ConfigureAwait(false);
        await PushInLaneAsync(["push", "--end-of-options", remote, $"refs/tags/{name}:refs/tags/{name}"], remote, ct)
            .ConfigureAwait(false);
    }

    /// <summary>Deletes the tag <paramref name="name"/> on <paramref name="remote"/> (<c>:refs/tags/&lt;name&gt;</c>),
    /// in one lane through the gate. The local tag stays.</summary>
    public async Task DeleteRemoteTagAsync(string name, string remote, CancellationToken ct = default)
    {
        await ValidateTagNameAsync(name).ConfigureAwait(false);
        await PushInLaneAsync(["push", "--end-of-options", remote, $":refs/tags/{name}"], remote, ct)
            .ConfigureAwait(false);
    }

    /// <summary>Deletes the branch <paramref name="name"/> on <paramref name="remote"/>
    /// (<c>:refs/heads/&lt;name&gt;</c>), in one lane through the gate.</summary>
    public async Task DeleteRemoteBranchAsync(string name, string remote, CancellationToken ct = default)
    {
        await ValidateBranchNameAsync(name).ConfigureAwait(false);
        await PushInLaneAsync(["push", "--end-of-options", remote, $":refs/heads/{name}"], remote, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Renames the branch <paramref name="name"/> on <paramref name="remote"/> to <paramref name="newName"/>: pushes
    /// <c>refs/remotes/&lt;remote&gt;/&lt;name&gt;</c> as <c>refs/heads/&lt;newName&gt;</c>, then deletes
    /// <c>refs/heads/&lt;name&gt;</c> there; both pushes in one lane, each through the gate. A failed first push
    /// leaves the old branch alone.
    /// </summary>
    public async Task RenameRemoteBranchAsync(string name, string newName, string remote, CancellationToken ct = default)
    {
        await ValidateBranchNameAsync(name).ConfigureAwait(false);
        await ValidateBranchNameAsync(newName).ConfigureAwait(false);
        await RequireRemoteAsync(remote, ct).ConfigureAwait(false);
        var target = new GitInvocation.NetworkTarget.Push(remote);
        await LaneAsync(async ops =>
        {
            await ops.NetworkExecAsync(
                ["push", "--end-of-options", remote, $"refs/remotes/{remote}/{name}:refs/heads/{newName}"], target)
                .ConfigureAwait(false);
            await ops.NetworkExecAsync(["push", "--end-of-options", remote, $":refs/heads/{name}"], target)
                .ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <summary>One push to <paramref name="remote"/> in one lane, through the gate, once the remote passed
    /// <see cref="RequireRemoteAsync"/> (a read: before the lane).</summary>
    private async Task PushInLaneAsync(IReadOnlyList<string> args, string remote, CancellationToken ct)
    {
        await RequireRemoteAsync(remote, ct).ConfigureAwait(false);
        await LaneAsync(ops => ops.NetworkExecAsync(args, new GitInvocation.NetworkTarget.Push(remote)), ct)
            .ConfigureAwait(false);
    }

    /// <summary>A lease is a full id as the callers pass it: 40 (SHA-1) or 64 (SHA-256) hex digits, never an
    /// abbreviation (which a ref name such as <c>cafe</c> could also be).</summary>
    private static bool IsFullObjectID(string text) => text.Length is 40 or 64 && text.All(char.IsAsciiHexDigit);
}

