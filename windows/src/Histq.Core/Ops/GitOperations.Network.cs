// The fetch family and the remotes' tags: Fetch All, Fetch <remote>, fetch one tag, the background (auto) fetch, and
// the listings of a remote's tags that the tag menu reads. All are ops of the Rust core ("What goes to a remote" in
// histq_core.h; core/histq-core/src/ops/network.rs), which checks the names, asks the token gate right before each git
// that goes to a remote and stops them all at one time limit. A public operation that moves refs takes the runner's
// write lane exactly once; the listings change nothing locally and run outside it. The background ops run nothing that
// the repo configures, and not at all in a repo that sets http.* or a remote proxy (GitInvocation.BackgroundFetchError).
//
// Pull, pullBranch, fetchRefspec, pruneRemoteBranchIfDeleted and pullRequestFiles are in GitOperations.Pull.cs and
// still run here. The Swift side is GitOperations.swift; its remoteTags(on:) takes no lane either.
namespace Histq.Core;

public sealed partial class GitOperations
{
    /// <summary>The time limit of <see cref="RemoteTagsAsync"/> when none is given.</summary>
    public static readonly TimeSpan DefaultRemoteTagsTimeout = TimeSpan.FromSeconds(20);

    /// <summary>The time limit of <see cref="BackgroundFetchAllAsync"/> when none is given (all remotes together).</summary>
    public static readonly TimeSpan DefaultBackgroundFetchTimeout = TimeSpan.FromSeconds(120);

    /// <summary>The time limit of <see cref="BackgroundRemoteTagsAsync"/> when none is given (all remotes together).</summary>
    public static readonly TimeSpan DefaultBackgroundRemoteTagsTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Fetches every remote <c>fetch --all</c> goes through (<see cref="FetchAllRemotesAsync"/>), one after the other in
    /// one lane, so the gate decides for each remote on its own: a remote on an account's host gets that host's token,
    /// any other runs with the user's own helpers. A remote that fails does not stop the others; then the repo's one
    /// remote throws its error as is, several throw <see cref="RemoteFetchFailure"/> naming each failed remote. All the
    /// remotes share one <see cref="NetworkTimeout"/>, and one reached after it fails with
    /// <see cref="GitErrorKind.Timeout"/>. A remote named like a remote group (<c>remotes.&lt;name&gt;</c>) runs without
    /// the token, as git runs it (the group's members); a group that contains itself is
    /// <see cref="GitOperationErrorKind.RemoteGroupLoop"/>, and nothing is fetched. <paramref name="ct"/> cancels only
    /// while the fetch waits in the lane.
    /// </summary>
    public Task FetchAllAsync(bool prune = true, CancellationToken ct = default) =>
        WriteOpAsync("fetch.all", OnRemote(new() { ["prune"] = prune }), ct);

    /// <summary>
    /// Fetches the existing remote <paramref name="remote"/> alone, as <see cref="FetchAllAsync"/> does. The name must be
    /// one <c>git remote</c> lists (<c>team/fork</c> too) and not start with <c>-</c>, else
    /// <see cref="GitOperationErrorKind.InvalidRemoteName"/>.
    /// </summary>
    public Task FetchAsync(string remote, bool prune = true, CancellationToken ct = default) =>
        WriteOpAsync("fetch.remote", OnRemote(new() { ["remote"] = remote, ["prune"] = prune }), ct);

    /// <summary>
    /// Fetches the tag <paramref name="tag"/> alone from <paramref name="remote"/> into <c>refs/tags/&lt;tag&gt;</c>,
    /// through the gate like every fetch, in one lane. Never forced: git refuses to overwrite a local tag of that name
    /// that points elsewhere. The tag name is checked as <see cref="ValidateTagNameAsync"/> checks it, the remote as
    /// <see cref="FetchAsync"/> checks it.
    /// </summary>
    public Task FetchTagAsync(string remote, string tag, CancellationToken ct = default) =>
        WriteOpAsync("fetch.tag", OnRemote(new() { ["remote"] = remote, ["tag"] = tag }), ct);

    /// <summary>
    /// The tags <paramref name="remote"/> has, name to peeled object id, asked through the gate like a fetch of that
    /// remote. Git keeps no local ref for a remote's tags, so this asks the remote itself, within
    /// <paramref name="timeout"/> (null = <see cref="DefaultRemoteTagsTimeout"/>). It changes nothing locally, so it does
    /// not take the lane, and <paramref name="ct"/> stops it, git included. The name is checked as
    /// <see cref="FetchAsync"/> checks it. Null: the remote pushes elsewhere than it fetches, so its listing would not
    /// say what a push or delete there finds (the network is not asked). Names are raw: sanitize them to show them.
    /// </summary>
    public Task<IReadOnlyDictionary<string, string>?> RemoteTagsAsync(
        string remote, TimeSpan? timeout = null, CancellationToken ct = default) =>
        RunOpAsync<IReadOnlyDictionary<string, string>?>(
            "remote_tags.read", OnRemote(new() { ["remote"] = remote }, timeout ?? DefaultRemoteTagsTimeout),
            static reply => reply.Decode<RemoteTags>().Tags, ct: ct);

    private sealed record RemoteTags(Dictionary<string, string>? Tags);

    /// <summary>
    /// A fetch nobody clicked (auto-fetch) of every remote <c>fetch --all</c> goes through
    /// (<see cref="FetchAllRemotesAsync"/>), one after the other in one turn of the runner's write lane, with
    /// <paramref name="profile"/> (its SSH key). The repo may be downloaded, so its config, hooks and credential helpers
    /// run nothing and no gc or maintenance runs after it; no helper is interactive. The gate decides for each remote on
    /// its own: a remote on the host of one of <paramref name="credentials"/> gets that host's token, any other the
    /// user's own helpers. A remote that fails does not stop the others; then <see cref="RemoteFetchFailure"/> names each
    /// failed remote with git's error, even in a repo with one remote. A repo with its own network config throws
    /// <see cref="GitInvocation.BackgroundFetchError"/> before anything runs: it is not fetched until the user asks. A
    /// remote named like a remote group of any config scope (<c>remotes.&lt;name&gt;</c>) is left out without a failure,
    /// since git would fetch the group's members, URLs nobody checked; a click on Fetch still fetches it.
    /// <paramref name="timeout"/> (null = <see cref="DefaultBackgroundFetchTimeout"/>) bounds all the remotes together,
    /// from the moment the lane is free, so a fetch never holds the lane long; a remote reached after it fails with
    /// <see cref="GitErrorKind.Timeout"/>. Returns the tags of each remote that fetched, name to peeled object id; a
    /// remote whose listing failed or got no time, or that pushes elsewhere than it fetches, is missing from it (a
    /// <see cref="RemoteFetchFailure"/> carries them too). <paramref name="ct"/> cancels only the wait for the lane.
    /// </summary>
    public static Task<IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>> BackgroundFetchAllAsync(
        bool prune, Profile? profile, IReadOnlyDictionary<string, string> @base, GitRunner runner, string cwd,
        IReadOnlyList<GitCredential>? credentials = null, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var ops = Background(profile, @base, runner, cwd, credentials);
        return ops.WriteOpAsync(
            "fetch.background", ops.OnRemote(new() { ["prune"] = prune }, timeout ?? DefaultBackgroundFetchTimeout),
            TagsByRemote, ct);
    }

    /// <summary>
    /// The tags of every remote, as <see cref="BackgroundFetchAllAsync"/> gives them but without a fetch, listed in the
    /// background as a repo opens. It changes nothing locally, so it does not take the write lane. A remote whose listing
    /// failed or got no time is only missing: <paramref name="timeout"/> (null =
    /// <see cref="DefaultBackgroundRemoteTagsTimeout"/>) bounds all the remotes together. <paramref name="ct"/> stops it
    /// (git included: a listing writes nothing).
    /// </summary>
    public static Task<IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>> BackgroundRemoteTagsAsync(
        Profile? profile, IReadOnlyDictionary<string, string> @base, GitRunner runner, string cwd,
        IReadOnlyList<GitCredential>? credentials = null, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var ops = Background(profile, @base, runner, cwd, credentials);
        return ops.RunOpAsync(
            "remote_tags.background", ops.OnRemote([], timeout ?? DefaultBackgroundRemoteTagsTimeout), TagsByRemote,
            ct: ct);
    }

    /// <summary>
    /// The remotes <c>git fetch --all</c> goes through: <c>git remote</c>, but those whose
    /// <c>remote.&lt;name&gt;.skipFetchAll</c> (or its older name <c>skipDefaultUpdate</c>) is true.
    /// </summary>
    public static Task<IReadOnlyList<string>> FetchAllRemotesAsync(
        GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct = default) =>
        new GitOperations(runner, cwd, env).RunOpAsync(
            "fetch.remotes", [], static reply => reply.Decode<FetchedRemotes>().Remotes, ct: ct);

    private sealed record FetchedRemotes(IReadOnlyList<string> Remotes);

    // Helpers.

    /// <summary>The operations of what nobody clicked. Their <see cref="Env"/> is that of a read, so no git of theirs can
    /// run what the repo configures, also one that the core gives no environment of its own.</summary>
    private static GitOperations Background(
        Profile? profile, IReadOnlyDictionary<string, string> @base, GitRunner runner, string cwd,
        IReadOnlyList<GitCredential>? credentials) =>
        new(runner, cwd, GitInvocation.Environment(null, @base, GitInvocation.Access.Read([])),
            networkEnv: GitInvocation.Environment(profile, @base),
            // Also without an account: the profile and the base count for the fetch itself.
            credential: new NetworkCredential(profile, @base, credentials ?? []));

    private static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> TagsByRemote(CoreView reply) =>
        reply.Decode<TagsReply>().Tags.ToDictionary(
            remote => remote.Key, remote => (IReadOnlyDictionary<string, string>)remote.Value, StringComparer.Ordinal);

    private sealed record TagsReply(Dictionary<string, Dictionary<string, string>> Tags);

    /// <summary><paramref name="fields"/> with the <c>NETWORK</c> of histq_core.h: all gits of the op that go to a remote
    /// end within <paramref name="timeout"/> (null = <see cref="NetworkTimeout"/>). <paramref name="hooksFolder"/>: for a
    /// push, see <see cref="GitInvocation.HooksFolder"/>.</summary>
    internal Dictionary<string, object?> OnRemote(
        Dictionary<string, object?> fields, TimeSpan? timeout = null, string? hooksFolder = null)
    {
        fields["network"] = GitInvocation.Network(NetworkEnv, Credential, timeout ?? NetworkTimeout, hooksFolder);
        return fields;
    }

    /// <summary>Refuses <paramref name="remote"/> with <see cref="GitOperationErrorKind.InvalidRemoteName"/> unless
    /// it does not start with <c>-</c> and <c>git remote</c> lists it. A read: runs before the lane.</summary>
    private async Task RequireRemoteAsync(string remote, CancellationToken ct)
    {
        var remotes = await GitInvocation.RemoteNamesAsync(Runner, Cwd, Env, ct).ConfigureAwait(false);
        if (remote.StartsWith('-') || !remotes.Contains(remote, StringComparer.Ordinal))
        {
            throw new GitOperationError(GitOperationErrorKind.InvalidRemoteName, remote);
        }
    }
}
