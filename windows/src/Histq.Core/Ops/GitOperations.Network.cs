// The fetch family and the remotes' tags: Fetch All, Fetch <remote>, fetch one tag, the background (auto) fetch, and
// the `ls-remote --tags` listings the tag menu reads. Each public operation that moves refs takes the runner's write
// lane exactly once (a lane body only calls ExecAsync, NetworkExecAsync or FetchRemoteAsync, never a public
// operation); the listings (`ls-remote`) change nothing locally and run outside it. A fetch only moves refs and
// writes objects: it never writes a worktree file.
//
// Safety: a remote name must be one `git remote` lists (and not start with `-`), a tag name passes
// ValidateTagNameAsync, every refspec is built here from those names (never taken from UI text), and each goes after
// `--end-of-options`. `--prune` only when asked. The token gate decides per command (NetworkExecAsync); the background
// fetch runs with the BackgroundFetch environment (the user's own helpers, never an interactive one) and does not run
// at all in a repo whose own config sets http.* or a remote proxy (GitInvocation.BackgroundFetchError).
//
// Pull, pullBranch, fetchRefspec, pruneRemoteBranchIfDeleted and pullRequestFiles are in GitOperations.Pull.cs.
//
// Ported from GitOperations.swift at 24127bc (fetchAll 380-415, fetch(remote:prune:) 417-426, remoteTags(on:) 454-470,
// pushesWhereItFetches 471-484, remoteTagObjects 485-498, backgroundFetchAll 499-564, backgroundRemoteTags 566-592,
// backgroundTagListing 611-625, fetchAllRemotes 627-643, fetchTag 1705-1723, fetchRemote and hostWithoutAccount
// 2062-2096). One deviation: remoteTags(on:) takes the lane on the Mac; RemoteTagsAsync does not (a listing).
using System.Runtime.ExceptionServices;
using System.Text;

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
    /// Fetches every remote <c>fetch --all</c> goes through (<see cref="FetchAllRemotesAsync"/>), one
    /// <c>fetch [--prune] &lt;remote&gt;</c> each in <c>git remote</c> order, in one lane, so the gate decides for each
    /// remote on its own: a remote on an account's host gets that host's token, any other runs with the user's own
    /// helpers. A remote that fails does not stop the others; then the repo's one remote throws its error as is, several
    /// throw <see cref="RemoteFetchFailure"/> naming each failed remote. All the remotes share one
    /// <see cref="NetworkTimeout"/>: each git fetch gets the time left once its remote passed the gate, and a remote
    /// reached after it fails with <see cref="GitErrorKind.Timeout"/>. A remote named like a remote group
    /// (<c>remotes.&lt;name&gt;</c>) runs without the token, as git runs it (the group's members). Git failing to list
    /// the remotes falls back to one <c>fetch --all</c> without the token. <paramref name="ct"/> cancels only while the
    /// fetch waits in the lane.
    /// </summary>
    public Task FetchAllAsync(bool prune = true, CancellationToken ct = default) =>
        LaneAsync(async ops =>
        {
            var deadline = NetworkDeadline(ops.NetworkTimeout);
            IReadOnlyList<string> remotes;
            try
            {
                remotes = await FetchAllRemotesAsync(ops.Runner, ops.Cwd, ops.Env).ConfigureAwait(false);
            }
            catch (GitError)
            {
                await ops.NetworkExecAsync(["fetch", "--all", .. PruneFlag(prune)], target: null).ConfigureAwait(false);
                return;
            }

            var failures = new List<RemoteFetchFailure.Failure>();
            foreach (var remote in remotes)
            {
                if (TimeLeft(deadline) <= TimeSpan.Zero)
                {
                    failures.Add(new RemoteFetchFailure.Failure(remote, GitError.Timeout()));
                    continue;
                }

                try
                {
                    await ops.WithNetworkDeadline(deadline).FetchRemoteAsync(remote, prune).ConfigureAwait(false);
                }
                catch (Exception error) when (error is GitError or NetworkTokenWithheld)
                {
                    failures.Add(new RemoteFetchFailure.Failure(remote, error));
                }
            }

            if (failures.Count == 0)
            {
                return;
            }

            if (remotes.Count == 1)
            {
                ExceptionDispatchInfo.Throw(failures[0].Error);
            }

            throw new RemoteFetchFailure(failures);
        }, ct);

    /// <summary>
    /// Fetches the existing remote <paramref name="remote"/> alone (<c>fetch [--prune] &lt;remote&gt;</c>), through the
    /// gate like every network command, in one lane. The name must be one <c>git remote</c> lists (<c>team/fork</c>
    /// too) and not start with <c>-</c>, else <see cref="GitOperationErrorKind.InvalidRemoteName"/>.
    /// </summary>
    public async Task FetchAsync(string remote, bool prune = true, CancellationToken ct = default)
    {
        await RequireRemoteAsync(remote, ct).ConfigureAwait(false);
        await LaneAsync(ops => ops.FetchRemoteAsync(remote, prune), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Fetches the tag <paramref name="tag"/> alone from <paramref name="remote"/> into <c>refs/tags/&lt;tag&gt;</c>,
    /// through the gate like every fetch, in one lane (<c>fetch --no-tags --no-write-fetch-head</c>). Never forced: git
    /// refuses to overwrite a local tag of that name that points elsewhere. The tag name is checked as
    /// <see cref="ValidateTagNameAsync"/> checks it, the remote as <see cref="FetchAsync"/> checks it.
    /// </summary>
    public async Task FetchTagAsync(string remote, string tag, CancellationToken ct = default)
    {
        await ValidateTagNameAsync(tag).ConfigureAwait(false);
        await RequireRemoteAsync(remote, ct).ConfigureAwait(false);
        await LaneAsync(ops => ops.NetworkExecAsync(
            ["fetch", "--no-tags", "--no-write-fetch-head", "--end-of-options", remote, $"refs/tags/{tag}:refs/tags/{tag}"],
            new GitInvocation.NetworkTarget.Fetch([remote])), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The tags <paramref name="remote"/> has (<c>ls-remote --tags &lt;remote&gt;</c>, through the gate like a fetch of
    /// that remote), name to peeled object id (<see cref="RemoteTagObjects"/>). Git keeps no local ref for a remote's
    /// tags, so this asks the remote itself, within <paramref name="timeout"/> (null =
    /// <see cref="DefaultRemoteTagsTimeout"/>). It changes nothing locally, so it does not take the lane. The name is
    /// checked as <see cref="FetchAsync"/> checks it. Null: the remote pushes elsewhere than it fetches, so its listing
    /// would not say what a push or delete there finds (the network is not asked).
    /// </summary>
    public async Task<IReadOnlyDictionary<string, string>?> RemoteTagsAsync(
        string remote, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        await RequireRemoteAsync(remote, ct).ConfigureAwait(false);
        if (!await PushesWhereItFetchesAsync(remote, Runner, Cwd, Env, ct).ConfigureAwait(false))
        {
            return null;
        }

        var listed = await WithNetworkDeadline(NetworkDeadline(timeout ?? DefaultRemoteTagsTimeout))
            .NetworkExecAsync(["ls-remote", "--tags", "--end-of-options", remote],
                new GitInvocation.NetworkTarget.Fetch([remote]))
            .ConfigureAwait(false);
        return RemoteTagObjects(listed.Text);
    }

    /// <summary>
    /// Whether <paramref name="remote"/>'s push URLs (<c>remote get-url --push --all</c>: <c>pushurl</c>,
    /// <c>pushInsteadOf</c>) are its fetch URLs (<c>remote get-url --all</c>), as git rewrites both.
    /// </summary>
    internal static async Task<bool> PushesWhereItFetchesAsync(
        string remote, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env,
        CancellationToken ct = default)
    {
        async Task<HashSet<string>> UrlsAsync(bool push)
        {
            List<string> args = ["remote", "get-url"];
            if (push)
            {
                args.Add("--push");
            }

            args.AddRange(["--all", "--end-of-options", remote]);
            var listed = await runner.RunAsync(args, cwd, env, timeout: TimeSpan.FromSeconds(10), ct: ct)
                .ConfigureAwait(false);
            return listed.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        }

        var fetchUrls = await UrlsAsync(push: false).ConfigureAwait(false);
        return fetchUrls.SetEquals(await UrlsAsync(push: true).ConfigureAwait(false));
    }

    /// <summary>
    /// The tags of an <c>ls-remote --tags</c> listing, name to peeled object id: <c>&lt;oid&gt; TAB
    /// refs/tags/&lt;name&gt;</c> per line, and for an annotated tag <c>&lt;peeled oid&gt; TAB
    /// refs/tags/&lt;name&gt;^{}</c> too, which wins wherever it comes in the listing (a server that leaves it out gives
    /// the tag object). Other lines are skipped. Names are raw: sanitize them to show them.
    /// </summary>
    internal static Dictionary<string, string> RemoteTagObjects(string listing)
    {
        const string marker = "\trefs/tags/";
        var objects = new Dictionary<string, string>(StringComparer.Ordinal);
        var peeled = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in listing.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = line.IndexOf(marker, StringComparison.Ordinal);
            if (tab < 0)
            {
                continue;
            }

            var oid = line[..tab];
            var reference = line[(tab + marker.Length)..];
            if (reference.EndsWith("^{}", StringComparison.Ordinal))
            {
                peeled[reference[..^3]] = oid;
            }
            else
            {
                objects[reference] = oid;
            }
        }

        foreach (var (name, oid) in peeled)
        {
            objects[name] = oid;
        }

        return objects;
    }

    /// <summary>
    /// A fetch nobody clicked (auto-fetch) of every remote <c>fetch --all</c> goes through
    /// (<see cref="FetchAllRemotesAsync"/>), one <c>fetch [--prune] &lt;remote&gt;</c> each in the runner's write lane
    /// (one lane for them all), with the <see cref="GitInvocation.Access.BackgroundFetch"/> environment and
    /// <paramref name="profile"/> (a fetch is network: its SSH key). The repo may be downloaded, so its config, hooks and
    /// credential helpers run nothing and no gc or maintenance runs after it; no helper is interactive. The gate decides
    /// for each remote on its own: a remote on the host of one of <paramref name="credentials"/> gets that host's token,
    /// any other the user's own helpers. A remote that fails does not stop the others; then
    /// <see cref="RemoteFetchFailure"/> names each failed remote with git's error, even in a repo with one remote.
    /// Listing the user's credential helpers, the remotes or the remote groups throws before anything runs, and so does
    /// a repo with its own network config (<see cref="GitInvocation.BackgroundFetchError"/>, see
    /// <see cref="GitInvocation.CredentialHelpersAsync"/>): it is not fetched until the user asks. A remote named like a
    /// remote group of any config scope (<c>remotes.&lt;name&gt;</c>) is left out without a failure, since
    /// <c>git fetch &lt;name&gt;</c> would fetch the group's members, URLs nobody checked; a click on Fetch still fetches
    /// it. <paramref name="timeout"/> (null = <see cref="DefaultBackgroundFetchTimeout"/>) bounds all the remotes
    /// together, from the moment the lane is free, so a fetch never holds the lane long: each git fetch gets the time
    /// left once its remote passed the gate, and a remote reached after it fails with <see cref="GitErrorKind.Timeout"/>.
    /// Returns the tags of each remote that fetched, name to peeled object id, listed right after its fetch
    /// (<c>ls-remote --tags</c>) with the same environment, in the time left; a remote whose listing failed or got no
    /// time, or that pushes elsewhere than it fetches, is missing from it (a <see cref="RemoteFetchFailure"/> carries
    /// them too). <paramref name="ct"/> cancels the listings before the lane and the wait for it, never a running git.
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>> BackgroundFetchAllAsync(
        bool prune, Profile? profile, IReadOnlyDictionary<string, string> @base, GitRunner runner, string cwd,
        IReadOnlyList<GitCredential>? credentials = null, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var (listingEnv, helpers, remotes) = await BackgroundListingAsync(@base, runner, cwd, ct).ConfigureAwait(false);
        var limit = timeout ?? DefaultBackgroundFetchTimeout;
        return await runner.MutateAsync<IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>>(async _ =>
        {
            var deadline = NetworkDeadline(limit);
            var failures = new List<RemoteFetchFailure.Failure>();
            var tags = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
            foreach (var remote in remotes)
            {
                if (TimeLeft(deadline) <= TimeSpan.Zero)
                {
                    failures.Add(new RemoteFetchFailure.Failure(remote, GitError.Timeout()));
                    continue;
                }

                var environment = await BackgroundEnvironmentAsync(
                    remote, profile, @base, helpers, credentials ?? [], runner, cwd).ConfigureAwait(false);
                string[] args = ["fetch", .. PruneFlag(prune), "--end-of-options", remote];
                // Measured after the gate, so the remotes together stay within the limit.
                var remaining = TimeLeft(deadline);
                if (remaining <= TimeSpan.Zero)
                {
                    failures.Add(new RemoteFetchFailure.Failure(remote, GitError.Timeout()));
                    continue;
                }

                try
                {
                    await runner.RunAsync(args, cwd, environment, timeout: remaining).ConfigureAwait(false);
                }
                catch (GitError error)
                {
                    failures.Add(new RemoteFetchFailure.Failure(remote, error));
                    continue;
                }

                // Its tags, for the tag menu; a listing that fails or gets no time only leaves the remote unknown, as
                // does a remote that pushes elsewhere than it fetches (or whose URLs could not be read).
                if (!await PushesWhereItFetchesOrFalseAsync(remote, runner, cwd, listingEnv, CancellationToken.None)
                        .ConfigureAwait(false))
                {
                    continue;
                }

                if (await BackgroundTagListingAsync(remote, environment, deadline, runner, cwd, CancellationToken.None)
                        .ConfigureAwait(false) is { } listed)
                {
                    tags[remote] = listed;
                }
            }

            if (failures.Count > 0)
            {
                throw new RemoteFetchFailure(failures, tags);
            }

            return tags;
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The tags of every remote <c>fetch --all</c> goes through (<see cref="FetchAllRemotesAsync"/>), name to peeled
    /// object id, listed in the background as a repo opens (<c>ls-remote --tags &lt;remote&gt;</c>, one remote after the
    /// other) with what <see cref="BackgroundFetchAllAsync"/> fetches a remote with: the background fetch environment,
    /// <paramref name="profile"/>, and each remote gated on its own. It changes nothing locally, so it does not take the
    /// write lane. A remote named like a remote group, or that pushes elsewhere than it fetches (or whose URLs could not
    /// be read), is left out, and so is a remote whose listing failed or got no time: <paramref name="timeout"/> (null =
    /// <see cref="DefaultBackgroundRemoteTagsTimeout"/>) bounds all the remotes together. Listing the user's credential
    /// helpers, the remotes or the remote groups throws before anything runs, and so does a repo with its own network
    /// config (<see cref="GitInvocation.BackgroundFetchError"/>). <paramref name="ct"/> stops it (git included: a
    /// listing writes nothing).
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>> BackgroundRemoteTagsAsync(
        Profile? profile, IReadOnlyDictionary<string, string> @base, GitRunner runner, string cwd,
        IReadOnlyList<GitCredential>? credentials = null, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var (listingEnv, helpers, remotes) = await BackgroundListingAsync(@base, runner, cwd, ct).ConfigureAwait(false);
        var deadline = NetworkDeadline(timeout ?? DefaultBackgroundRemoteTagsTimeout);
        var tags = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
        foreach (var remote in remotes)
        {
            if (TimeLeft(deadline) <= TimeSpan.Zero)
            {
                break;
            }

            if (!await PushesWhereItFetchesOrFalseAsync(remote, runner, cwd, listingEnv, ct).ConfigureAwait(false))
            {
                continue;
            }

            var environment = await BackgroundEnvironmentAsync(
                remote, profile, @base, helpers, credentials ?? [], runner, cwd, ct).ConfigureAwait(false);
            if (await BackgroundTagListingAsync(remote, environment, deadline, runner, cwd, ct).ConfigureAwait(false)
                is { } listed)
            {
                tags[remote] = listed;
            }
        }

        return tags;
    }

    /// <summary>
    /// The remotes <c>git fetch --all</c> goes through: <c>git remote</c>, but those whose
    /// <c>remote.&lt;name&gt;.skipFetchAll</c> (or its older name <c>skipDefaultUpdate</c>) is true.
    /// </summary>
    public static async Task<IReadOnlyList<string>> FetchAllRemotesAsync(
        GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct = default)
    {
        const string prefix = "remote.";
        var remotes = await GitInvocation.RemoteNamesAsync(runner, cwd, env, ct).ConfigureAwait(false);
        var result = await runner.RunAsync(
            ["config", "-z", "--type=bool", "--get-regexp", @"^remote\..*\.(skipfetchall|skipdefaultupdate)$"],
            cwd, env, timeout: TimeSpan.FromSeconds(10), allowedExitCodes: [0, 1], ct: ct).ConfigureAwait(false);
        var skipped = new Dictionary<string, bool>(StringComparer.Ordinal);
        // `remote.<name>.<key>\n<true|false>\0` per entry, in git's order: the last one wins.
        foreach (var entry in GitInvocation.SplitOnNul(result.Stdout))
        {
            var parts = Encoding.UTF8.GetString(entry.Span).Split('\n', 2);
            var dot = parts[0].LastIndexOf('.');
            if (parts.Length != 2 || dot < prefix.Length || !parts[0].StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            skipped[parts[0][prefix.Length..dot]] = parts[1] == "true";
        }

        return remotes.Where(remote => !skipped.TryGetValue(remote, out var skip) || !skip).ToList();
    }

    // Helpers.

    /// <summary>
    /// <c>fetch [--prune] &lt;remote&gt;</c> through the gate. Inside the lane: only from a lane body, never on its own.
    /// When git could not sign in to a remote whose fetch URL is <c>https://&lt;host&gt;/...</c> on a host the profile
    /// has no account for, throws <see cref="NetworkTokenWithheld"/> with
    /// <see cref="NetworkTokenWithheld.WithheldReason.NoAccount"/>, so the message can say so.
    /// </summary>
    internal async Task FetchRemoteAsync(string remote, bool prune)
    {
        try
        {
            await NetworkExecAsync(["fetch", .. PruneFlag(prune), "--end-of-options", remote],
                new GitInvocation.NetworkTarget.Fetch([remote])).ConfigureAwait(false);
        }
        catch (GitError error) when (error.Kind == GitErrorKind.Auth)
        {
            if (await HostWithoutAccountAsync(remote).ConfigureAwait(false) is not { } host)
            {
                throw;
            }

            throw new NetworkTokenWithheld(new NetworkTokenWithheld.WithheldReason.NoAccount(host), error);
        }
    }

    /// <summary>
    /// The host of the first fetch URL of <paramref name="remote"/> (as git rewrites it) that is https on a host none of
    /// the profile's accounts has (a usable token or not: an account whose token is unusable is still an account); null
    /// when there is none or git cannot list them.
    /// </summary>
    private async Task<string?> HostWithoutAccountAsync(string remote)
    {
        var accountHosts = (Credential?.Credentials ?? [])
            .Select(credential => HostingHttp.ValidatedHost(credential.Host))
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        string urls;
        try
        {
            urls = (await Runner.RunAsync(["remote", "get-url", "--all", "--end-of-options", remote], Cwd, Env,
                timeout: TimeSpan.FromSeconds(10)).ConfigureAwait(false)).Text;
        }
        catch (GitError)
        {
            return null;
        }

        const string scheme = "https://";
        foreach (var url in urls.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!url.StartsWith(scheme, StringComparison.Ordinal))
            {
                continue;
            }

            var rest = url[scheme.Length..];
            var slash = rest.IndexOf('/', StringComparison.Ordinal);
            var authority = slash < 0 ? rest : rest[..slash];
            // A userinfo part (`user@`) is not the host.
            var last = authority.Split('@', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
            if (last is not null && HostingHttp.ValidatedHost(last) is { } host && !accountHosts.Contains(host))
            {
                return host;
            }
        }

        return null;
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

    /// <summary>What a background fetch or listing needs before anything runs, read under a read environment (so a
    /// token helper is never listed and replayed as one of the user's helpers): that environment, the user's own
    /// credential helpers (throws <see cref="GitInvocation.BackgroundFetchError"/> for a repo with its own network
    /// config), and the remotes <c>fetch --all</c> goes through but those a remote group shadows.</summary>
    private static async Task<(Dictionary<string, string> ListingEnv, IReadOnlyList<GitInvocation.ConfigEntry> Helpers,
        List<string> Remotes)> BackgroundListingAsync(
        IReadOnlyDictionary<string, string> @base, GitRunner runner, string cwd, CancellationToken ct)
    {
        var listingEnv = GitInvocation.Environment(null, @base, GitInvocation.Access.Read([]));
        var helpers = await GitInvocation.CredentialHelpersAsync(runner, cwd, listingEnv, ct).ConfigureAwait(false);
        var groups = await GitInvocation.RemoteGroupsAsync(runner, cwd, listingEnv, ct).ConfigureAwait(false);
        var remotes = (await FetchAllRemotesAsync(runner, cwd, listingEnv, ct).ConfigureAwait(false))
            .Where(remote => !groups.Contains(remote))
            .ToList();
        return (listingEnv, helpers, remotes);
    }

    /// <summary><see cref="PushesWhereItFetchesAsync"/>, false when git cannot read the URLs.</summary>
    private static async Task<bool> PushesWhereItFetchesOrFalseAsync(
        string remote, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct)
    {
        try
        {
            return await PushesWhereItFetchesAsync(remote, runner, cwd, env, ct).ConfigureAwait(false);
        }
        catch (GitError)
        {
            return false;
        }
    }

    /// <summary><paramref name="remote"/>'s tags (<c>ls-remote --tags</c>, <see cref="RemoteTagObjects"/>) with
    /// <paramref name="env"/>, in the time left before <paramref name="deadline"/>; null when no time is left or git
    /// fails.</summary>
    private static async Task<Dictionary<string, string>?> BackgroundTagListingAsync(
        string remote, IReadOnlyDictionary<string, string> env, long deadline, GitRunner runner, string cwd,
        CancellationToken ct)
    {
        var left = TimeLeft(deadline);
        if (left <= TimeSpan.Zero)
        {
            return null;
        }

        try
        {
            var listed = await runner.RunAsync(
                ["ls-remote", "--tags", "--end-of-options", remote], cwd, env, timeout: left, ct: ct).ConfigureAwait(false);
            return RemoteTagObjects(listed.Text);
        }
        catch (GitError)
        {
            return null;
        }
    }

    private static string[] PruneFlag(bool prune) => prune ? ["--prune"] : [];
}
