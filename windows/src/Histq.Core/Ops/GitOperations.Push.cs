// The push family: push a branch (with an upstream or a lease), push --mirror, push a tag, and delete or rename a
// branch or tag on a remote. All are ops of the Rust core ("What goes to a remote" in histq_core.h;
// core/histq-core/src/ops/network.rs), each in one turn of the runner's write lane. A push changes the remote, not the
// worktree, so nothing here is journaled (UndoJournal.NotUndoable says why).
//
// Safety: the core checks every name before git runs (existing ones too), so none brings a `:` or an option into the
// refspec, and asks the token gate right before each push: a push with a token runs the repo's pre-push hook only
// through the wrapper in HooksFolder, which hides the token from it. A push that git ended well counts as done, also
// when the time ran out just then; after an error the remote can have it all the same.
//
// The Swift side is GitOperations.swift, which has no rename there.
namespace Histq.Core;

public sealed partial class GitOperations
{
    /// <summary>
    /// Pushes the local <paramref name="branch"/> to <paramref name="remoteBranch"/> (null: the same name) on
    /// <paramref name="remote"/>, in one lane through the gate. <paramref name="setUpstream"/> adds <c>-u</c>.
    /// <paramref name="forceWithLease"/> is the sha the remote branch must still have, else git refuses the push
    /// (<see cref="GitErrorKind.NonFastForward"/>); one that is not a full object id (40 or 64 hex digits) is refused
    /// before git runs (<see cref="GitOperationErrorKind.InvalidObjectID"/>). The names are checked as
    /// <see cref="ValidateBranchNameAsync"/> checks them, the remote as <see cref="FetchAsync"/> checks it.
    /// </summary>
    public Task PushAsync(
        string branch, string remote, string? remoteBranch = null, bool setUpstream = false,
        string? forceWithLease = null, CancellationToken ct = default) =>
        PushOpAsync(
            "push.branch",
            new()
            {
                ["remote"] = remote,
                ["branch"] = branch,
                ["remote_branch"] = remoteBranch,
                ["set_upstream"] = setUpstream,
                ["lease"] = forceWithLease,
            }, ct);

    /// <summary>Mirrors every ref to <paramref name="remote"/> (<c>push --mirror</c>: deletes the remote refs missing
    /// here), in one lane through the gate. The caller confirms first.</summary>
    public Task PushMirrorAsync(string remote, CancellationToken ct = default) =>
        PushOpAsync("push.mirror", new() { ["remote"] = remote }, ct);

    /// <summary>Pushes the tag <paramref name="name"/> to <paramref name="remote"/>, in one lane through the
    /// gate.</summary>
    public Task PushTagAsync(string name, string remote, CancellationToken ct = default) =>
        PushOpAsync("push.tag", new() { ["remote"] = remote, ["tag"] = name }, ct);

    /// <summary>Deletes the tag <paramref name="name"/> on <paramref name="remote"/>, in one lane through the gate. The
    /// local tag stays.</summary>
    public Task DeleteRemoteTagAsync(string name, string remote, CancellationToken ct = default) =>
        PushOpAsync("push.delete", new() { ["remote"] = remote, ["kind"] = "tag", ["name"] = name }, ct);

    /// <summary>Deletes the branch <paramref name="name"/> on <paramref name="remote"/>, in one lane through the
    /// gate.</summary>
    public Task DeleteRemoteBranchAsync(string name, string remote, CancellationToken ct = default) =>
        PushOpAsync("push.delete", new() { ["remote"] = remote, ["kind"] = "branch", ["name"] = name }, ct);

    /// <summary>
    /// Renames the branch <paramref name="name"/> on <paramref name="remote"/> to <paramref name="newName"/>: pushes what
    /// the last fetch found on it under the new name, then deletes the old one there; both pushes in one lane, each
    /// through the gate, within one <see cref="NetworkTimeout"/>. A failed first push leaves the old branch alone. The
    /// same name twice is <see cref="GitOperationErrorKind.InvalidBranchName"/>.
    /// </summary>
    public Task RenameRemoteBranchAsync(string name, string newName, string remote, CancellationToken ct = default) =>
        PushOpAsync("push.rename_branch", new() { ["remote"] = remote, ["name"] = name, ["new_name"] = newName }, ct);

    /// <summary>One push op in one lane, with a folder for the hook of a push that gets a token.</summary>
    private Task PushOpAsync(string name, Dictionary<string, object?> fields, CancellationToken ct) =>
        LaneAsync(async ops =>
        {
            var hooks = ops.Credential is null ? null : GitInvocation.HooksFolder();
            try
            {
                await ops.RunOpAsync(name, ops.OnRemote(fields, hooksFolder: hooks), static _ => true, writes: true)
                    .ConfigureAwait(false);
            }
            finally
            {
                if (hooks is not null)
                {
                    GitInvocation.RemoveHooksFolder(hooks);
                }
            }
        }, ct);
}
