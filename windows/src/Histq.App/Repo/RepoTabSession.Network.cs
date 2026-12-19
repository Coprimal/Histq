// Ported from App/Repo/RepoSession.swift at 24127bc: the auto-fetch state (1225-1227), the preferences observer
// (1384-1389), scheduleAutoFetch (1744-1758), autoFetch (1777) and its static half (1817), the timer cancelled on close
// (1552, 1571), listRemoteTagsOnOpen (1892) and backgroundRemoteTags (1919); the remote-tags state (1037-1050),
// TagsFilter (477), listRemoteTags and checkRemoteTags (1830-1886), noteRemoteTags's fetches (1962-1963, 6616) and
// the remotes' tags dropped with their remote (2495-2501), the fetchTag write (6367); Fetch All and a remote's Fetch from
// App/Repo/RepoActionBar.swift (fetchAll, fetch(remote:), 198-207) and Write.notUndoable's fetch reason
// (UndoJournal.NotUndoable.Fetch.Reason() in Core); the host key check from RepoSession.swift at 24127bc (checkHostKey,
// trustHost, remoteHost, scan and trust: 6960-7030). The remote-tags generation guard from App/Repo/RepoSession.swift at
// 6fd6694 (remoteTagsGeneration, checked by autoFetch and listRemoteTags), kept per remote here. The code host's lists
// read again after an auto-fetch (1839) and a user Fetch All, Fetch or Pull (6607) from RepoSession.swift at 76522de,
// and the remotes handed to the code host's store with each read of them (RepoTabSession.Hosting.cs); pruneMergedBranch
// (RepoActionBar.swift 177-196 at 76522de), after a pull request's merge, and the checkoutPullRequest write (6405-6414 at
// 76522de), a pull request's Checkout Locally.
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Histq.App.Settings;
using Histq.App.Shell;
using Histq.App.Support;
using Histq.Core;
using Microsoft.UI.Dispatching;

namespace Histq.App.Repo;

/// <summary>
/// The tab's network operations.
/// <para>
/// <see cref="FetchAllAsync"/> and <see cref="FetchRemoteAsync"/> are user operations: they run through the operation
/// runner (<see cref="RunAsync(RepoOperation, Func{GitOperations, CancellationToken, Task})"/>) as network writes
/// (<see cref="RepoOperation.IsNetwork"/>: the profile's account tokens, through the token gate), shown as running from
/// the click, the status and the refs read again after, a failure as the runner's failure toast, pruning when
/// <see cref="PrefKey.PruneOnFetch"/> is on.
/// </para>
/// <para>
/// Auto-fetch: from <see cref="Start"/> the tab follows <see cref="PrefKey.AutoFetchMinutes"/> (read off the UI thread,
/// at start and on each <see cref="WindowManager.PreferenceChanged"/> of that key); only the offered intervals
/// (<see cref="OfferedAutoFetchMinutes"/>) start a timer, any other value is off, so a hand-written value never fetches
/// in a tight loop. Each tick, on the UI thread, is skipped while an operation of this tab runs; otherwise
/// <see cref="GitOperations.BackgroundFetchAllAsync"/> runs off the UI thread once the profile is resolved
/// (<see cref="ProfileResolved"/>, awaited before the write lane) with the tab's profile, the base environment, the
/// session's runner (its write lane), the tab's folder and the profile's account tokens, pruning per
/// <see cref="PrefKey.PruneOnFetch"/>; then the status and the refs are read again (held while the tab is hidden, as a
/// write's refresh is) and the tags of each remote listed after its fetch go into <see cref="RemoteTags"/>. A failure is
/// only logged (its kinds, never git's words), no toast: failure toasts are for the user's own operations. Off or a
/// value not offered stops the timer, and so does <see cref="Dispose"/> (the Mac cancels it when the tab closes); a
/// hidden tab never pauses it and keeps fetching.
/// </para>
/// <para>
/// With the first refs handed out, while auto-fetch is on, every remote's tags are listed once in the background
/// (<see cref="GitOperations.BackgroundRemoteTagsAsync"/>, auto-fetch's environment), so the Tags card knows where each
/// tag lives without a click; a failure is only logged.
/// </para>
/// <para>
/// The Tags card's remote status: <see cref="RemoteNames"/> (read with each refs read), <see cref="RemoteTags"/> and
/// <see cref="RemoteTagsStateOf"/> per remote, <see cref="TagsFilter"/>; <see cref="CheckRemoteTagsAsync"/> lists every
/// remote on a click, a user Fetch All or remote Fetch lists the remotes it fetched again, and
/// <see cref="FetchTagAsync"/> fetches a tag only a remote has.
/// </para>
/// <para>
/// Trust Host (checkHostKey and trustHost at 24127bc): a user fetch that fails on a host key known_hosts does not have
/// yet (never a changed one, <see cref="IsUnknownHostKey"/>) raises <see cref="HostKeyUntrusted"/> just before its
/// <see cref="WriteFailed"/>; the window's Trust Host dialog resolves the host, scans it with
/// <see cref="ScanHostKeyAsync"/> and writes it with <see cref="TrustHostKeyAsync"/>, then runs the retry once.
/// </para>
/// </summary>
internal sealed partial class RepoTabSession
{
    /// <summary>The auto-fetch intervals Settings › General offers, in minutes, Off left out
    /// (GeneralSettings.offeredAutoFetchMinutes at 24127bc); any other stored value is off.</summary>
    internal static readonly IReadOnlyList<int> OfferedAutoFetchMinutes = [3, 5, 10, 30];

    /// <summary>Serializes the reads of the interval and the timer's restarts (worker threads only: the UI thread never
    /// takes it, since a read may wait for a preference write).</summary>
    private readonly Lock _autoFetchGate = new();

    /// <summary>The interval the timer runs at, in minutes; 0 = off (under _autoFetchGate).</summary>
    private int _autoFetchMinutes;
#if HISTQ_QA

    /// <summary>The tab's first schedule ran (under _autoFetchGate): a tab that starts off records its "stopped"
    /// event once.</summary>
    private bool _qaAutoFetchScheduled;
#endif

    /// <summary>The running timer's stop; null while off. Swapped with <see cref="Interlocked.Exchange{T}(ref T, T)"/>
    /// (a restart under _autoFetchGate, <see cref="StopAutoFetch"/> without it).</summary>
    private CancellationTokenSource? _autoFetchTimer;

    /// <summary>The remotes' tags as last listed (UI thread): remote name to tag name to peeled object id.</summary>
    private readonly Dictionary<string, IReadOnlyDictionary<string, string>> _remoteTags = new(StringComparer.Ordinal);

    /// <summary>The remotes whose last listing found that they push elsewhere than they fetch (UI thread).</summary>
    private readonly HashSet<string> _remoteTagsUnlistable = new(StringComparer.Ordinal);

    /// <summary>The remotes whose last user-triggered listing failed (UI thread).</summary>
    private readonly HashSet<string> _remoteTagsFailed = new(StringComparer.Ordinal);

    /// <summary>The listings of each remote running now, by remote (UI thread).</summary>
    private readonly Dictionary<string, int> _remoteTagsListing = new(StringComparer.Ordinal);

    /// <summary>Each remote's remote-tags generation (UI thread): bumped when a listing of it starts, when a background
    /// listing's result for it lands, and when this tab changes or drops its state (a tag pushed or deleted there, the
    /// remote removed, renamed or repointed, or gone from the names). Never reset nor removed, so a number is never
    /// reused for a remote.</summary>
    private readonly Dictionary<string, int> _remoteTagsGeneration = new(StringComparer.Ordinal);

    /// <summary>The repo's remotes as last read (<c>git remote</c>, UI thread); null before the first read.</summary>
    private IReadOnlyList<string>? _remoteNames;

    /// <summary>A read of the remotes' names runs, and another was asked meanwhile (UI thread).</summary>
    private bool _remoteNamesReading;
    private bool _remoteNamesAgain;

    /// <summary>Check Remote Tags runs (UI thread).</summary>
    private bool _checkingRemoteTags;

    /// <summary>The on-open listing was started, or not needed (UI thread).</summary>
    private bool _listedRemoteTagsOnOpen;

    /// <summary>The tags each remote has, name to peeled object id (the commit an annotated tag points at), as last
    /// listed (auto-fetch, the on-open listing, Check Remote Tags, the listing after a Fetch); a missing remote is
    /// unknown. A listing that runs keeps the previous one until it ends. Names are raw: sanitize them to show them. UI
    /// thread.</summary>
    internal IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> RemoteTags => _remoteTags;

    /// <summary>The repo's remotes (<c>git remote</c>), read again with each refs read; null before the first read.
    /// Raw. UI thread.</summary>
    internal IReadOnlyList<string>? RemoteNames => _remoteNames;

    /// <summary>The remotes whose listing would not say what a push finds there (their push URL differs from their
    /// fetch URL), as their last listing found (the Mac's remoteTagsUnlistable): the Tags card decides "Local only"
    /// over the other remotes. Raw. UI thread.</summary>
    internal IReadOnlyCollection<string> RemoteTagsUnlistable => _remoteTagsUnlistable;

    /// <summary>Check Remote Tags runs, or a listing of some remote's tags does. UI thread.</summary>
    internal bool RemoteTagsLoading => _checkingRemoteTags || _remoteTagsListing.Count > 0;

    /// <summary>Check Remote Tags runs (its menu item is off meanwhile). UI thread.</summary>
    internal bool CheckingRemoteTags => _checkingRemoteTags;

    /// <summary>Where <paramref name="remote"/>'s tags stand: being listed, listed (<see cref="RemoteTags"/>), pushing
    /// elsewhere than it fetches, its last listing failed, or never listed. UI thread.</summary>
    internal RemoteTagsState RemoteTagsStateOf(string remote) =>
        _remoteTagsListing.ContainsKey(remote) ? RemoteTagsState.Loading
        : _remoteTagsUnlistable.Contains(remote) ? RemoteTagsState.Unlistable
        : _remoteTags.ContainsKey(remote) ? RemoteTagsState.Loaded
        : _remoteTagsFailed.Contains(remote) ? RemoteTagsState.Failed
        : RemoteTagsState.Unknown;

    /// <summary>The Tags card's filter (its "…" menu), in memory for the tab's life as on the Mac: All lists the tags
    /// only a remote has too. UI thread.</summary>
    internal TagsFilter TagsFilter { get; set; } = TagsFilter.All;

    /// <summary><see cref="RemoteTags"/>, <see cref="RemoteNames"/>, <see cref="RemoteTagsUnlistable"/> or the
    /// listings running (<see cref="RemoteTagsLoading"/>) changed. UI thread.</summary>
    internal event Action? RemoteTagsChanged;

    /// <summary><paramref name="remote"/>'s remote-tags generation now (0: never bumped): a listing result lands only
    /// when it still carries the remote's newest generation, so an older listing never overwrites a newer one (or the
    /// state after a tag push or delete). Raw name. UI thread.</summary>
    internal int RemoteTagsGenerationOf(string remote) => _remoteTagsGeneration.GetValueOrDefault(remote);

    /// <summary>A user-triggered listing of one remote ended (<see cref="ListRemoteTagsAsync"/>): the remote (raw), the
    /// generation the listing took as it started, and whether its result landed (false: a newer listing started, or the
    /// remote's state was changed or dropped meanwhile, and the result was dropped). Raised after the state changed. UI
    /// thread.</summary>
    internal event Action<string, int, bool>? RemoteTagsListed;

    /// <summary>
    /// Fetch All (the Sync capsule's Fetch and its Pull ▾ menu): every remote <c>fetch --all</c> goes through, one after
    /// the other, pruning when <see cref="PrefKey.PruneOnFetch"/> is on, as a network operation titled "Fetch" (the
    /// Mac's), shown running as <see cref="WriteAction.Fetch"/>. Then the tags of the
    /// remotes that fetched are listed again (noteRemoteTags at 24127bc), so the Tags card's marks are not stale. True
    /// when it went through. UI thread; returns there.
    /// </summary>
    internal async Task<bool> FetchAllAsync()
    {
        RemoteFetchFailure? partial = null;
        bool done = await RunAsync(FetchOperation("Fetch", new FetchRetry(null, FetchAllAsync), busy: true), async (ops, ct) =>
        {
            try
            {
                await ops.FetchAllAsync(_preferences.Get<bool>(PrefKey.PruneOnFetch), ct).ConfigureAwait(false);
            }
            catch (RemoteFetchFailure failure)
            {
                // Some remotes only: the others fetched.
                partial = failure;
                throw;
            }
        });
        if (done)
        {
            _ = RelistRemoteTagsAsync(null, null);
            RefreshHostingAfterFetch();
        }
        else if (partial is not null)
            _ = RelistRemoteTagsAsync(null, partial.Failures.Select(failure => failure.Remote).ToHashSet(StringComparer.Ordinal));
        return done;
    }

    /// <summary>
    /// A remote's Fetch: <paramref name="remote"/> alone (raw: a name <c>git remote</c> lists; Core refuses any other),
    /// pruning as Fetch All does, titled "Fetch &lt;remote&gt;"; then that remote's tags are listed again. True when it
    /// went through. UI thread; returns there.
    /// </summary>
    internal async Task<bool> FetchRemoteAsync(string remote)
    {
        bool done = await RunAsync(
            FetchOperation("Fetch " + remote, new FetchRetry(remote, () => FetchRemoteAsync(remote)), busy: true),
            (ops, ct) => ops.FetchAsync(remote, _preferences.Get<bool>(PrefKey.PruneOnFetch), ct));
        if (done)
        {
            _ = RelistRemoteTagsAsync([remote], null);
            RefreshHostingAfterFetch();
        }

        return done;
    }

    /// <summary>
    /// Fetches the tag <paramref name="tag"/> alone from <paramref name="remote"/> (a dimmed remote-only row's Fetch;
    /// both raw, checked by Core), titled "Fetch &lt;tag&gt; from &lt;remote&gt;" (the Mac's), as a network operation;
    /// the refs are read again after it. Never forced. True when it went through. UI thread; returns there.
    /// </summary>
    internal Task<bool> FetchTagAsync(string remote, string tag) =>
        RunAsync(FetchOperation($"Fetch {tag} from {remote}", new FetchRetry(remote, () => FetchTagAsync(remote, tag))),
            (ops, ct) => ops.FetchTagAsync(remote, tag, ct));

    /// <summary>
    /// Check Remote Tags (the Tags card's menu, checkRemoteTags at 24127bc): lists the tags of every remote as a click
    /// does (those Fetch All skips too), with the tab's profile and its account tokens, through the token gate
    /// (<see cref="GitOperations.RemoteTagsAsync"/>; a remote that pushes elsewhere than it fetches is not asked and
    /// stays unknown). <see cref="CheckingRemoteTags"/> from the click (<see cref="RemoteTagsChanged"/> at once) until it
    /// ends; the remotes whose listing failed show in one failure toast titled "Check remote tags failed", each with
    /// git's words. Not a write: no refresh, Undo untouched. Nothing while one runs. UI thread; returns there; never throws.
    /// </summary>
    internal async Task CheckRemoteTagsAsync()
    {
        if (_disposed || _checkingRemoteTags)
            return;
        const string title = "Check remote tags";
        _checkingRemoteTags = true;
        RunningOperation running = BeginRunning(title);
        RaiseRemoteTagsChanged();
        try
        {
            List<RemoteFetchFailure.Failure> failures = await ListRemoteTagsAsync(null, all: true, skipped: null);
            if (failures.Count > 0 && !_disposed)
                WriteFailed?.Invoke(Failure(new RepoOperation(title), new RemoteFetchFailure(failures)));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception error)
        {
            if (!_disposed)
            {
                try
                {
                    WriteFailed?.Invoke(Failure(new RepoOperation(title), error));
                }
                catch (Exception toast)
                {
                    CrashLog.Recovered("RepoTabSession.CheckRemoteTags (toast)", toast);
                }
            }
        }
        finally
        {
            _checkingRemoteTags = false;
            EndRunning(running);
            RaiseRemoteTagsChanged();
        }
    }

    /// <summary>
    /// After a pull request of <paramref name="branch"/> (a branch of the tab's code host remote) merged
    /// (pruneMergedBranch, RepoActionBar.swift 177-196 at 76522de): when the host deleted the branch, its
    /// remote-tracking branch goes (<see cref="GitOperations.PruneRemoteBranchIfDeletedAsync"/>, a network write through
    /// the write lane and the token gate, the status and the refs read again after it) and a success toast says so.
    /// Quiet otherwise, a failure too (the merge went through): no running status, no failure toast, Undo untouched.
    /// The host may delete the branch a moment after the merge: a branch still there is asked about once more, 3 s
    /// later. Nothing without a connected remote. UI thread.
    /// </summary>
    internal void PruneMergedBranch(string branch)
    {
        if (_disposed || Hosting.Api is not { } api)
            return;
        _ = PruneMergedBranchAsync(branch, api.Remote, HostingStore.KindName(api.Client.Kind));
    }

    private async Task PruneMergedBranchAsync(string branch, string remote, string host)
    {
        var operation = new RepoOperation("Prune " + branch) { IsNetwork = true };

        async Task<bool?> PruneAsync()
        {
            try
            {
                return await RunWriteAsync(operation, (ops, ct) => ops.PruneRemoteBranchIfDeletedAsync(remote, branch, ct),
                    new StrongBox<int>(), new StrongBox<IReadOnlyDictionary<string, string>?>());
            }
            catch (Exception error)
            {
                // Its kind only: git's words may quote the remote's URL.
                if (error is not OperationCanceledException)
                    Trace.WriteLine($"Histq: the merged branch's remote-tracking branch not pruned: {error.GetType().Name}");
                return null;
            }
        }

        bool? pruned = await PruneAsync();
        if (pruned == false)
        {
            await Task.Delay(TimeSpan.FromSeconds(3));
            if (_disposed)
                return;
            pruned = await PruneAsync();
        }

        if (_disposed || pruned != true)
            return;
        OperationSucceeded?.Invoke($"{DisplayText.Sanitize(branch)} was deleted on {host}",
            $"Its remote-tracking branch {DisplayText.Sanitize(remote)}/{DisplayText.Sanitize(branch)} is removed.");
    }

    /// <summary>
    /// A pull request's Checkout Locally when <c>pr/&lt;number&gt;</c> does not exist yet (the checkoutPullRequest write,
    /// RepoSession.swift 6405-6414 at 76522de): <paramref name="way"/>'s ref of <paramref name="remote"/>
    /// (<c>pull/12/head</c>), or its branch of its own remote, fetched into the new branch
    /// (<see cref="GitOperations.FetchRefspecAsync"/>, never forced), then that branch checked out with the local changes as
    /// <paramref name="mode"/> says (Stash or Carry, as for <see cref="CheckoutBranchAsync"/>). One network write through
    /// the token gate that makes a branch (a missing profile refuses it), titled <paramref name="title"/> ("Checkout #12"),
    /// busy as a checkout with <c>pr/&lt;number&gt;</c> in <see cref="CheckingOut"/>; an unknown host key offers Trust Host
    /// and runs it again; the remote's tags are listed again after it (noteRemoteTags, 1996). Not marked not-undoable (the
    /// Mac's Write.notUndoable leaves it out). False, and nothing runs, for an unavailable way or while a checkout runs.
    /// UI thread; returns there.
    /// </summary>
    internal Task<bool> CheckoutPullRequestAsync(
        HostedCheckout way, int number, string remote, string title, GitOperations.AutostashMode mode) =>
        CheckoutPullRequestAsync(way, number, remote, title, mode, retry: false);

    /// <param name="retry">Trust Host's run again: not refused by the failed run's checkout, which stays in
    /// <see cref="CheckingOut"/> until its refs are read.</param>
    private async Task<bool> CheckoutPullRequestAsync(
        HostedCheckout way, int number, string remote, string title, GitOperations.AutostashMode mode, bool retry)
    {
        if (_disposed || (!retry && CheckingOut is not null))
            return false;
        string branch = "pr/" + number.ToString(System.Globalization.CultureInfo.InvariantCulture);
        (string from, string refspec) = way switch
        {
            HostedCheckout.Ref named => (remote, $"{named.Name}:{branch}"),
            HostedCheckout.Branch other => (other.Remote, $"heads/{other.Name}:{branch}"),
            _ => ("", ""),
        };
        if (from.Length == 0)
            return false;

        var checkout = new RunningCheckout(branch);
        _checkouts.Add(checkout);
        int refresh = 0;
        try
        {
            OperationResult<bool> result = await RunAsync(
                new RepoOperation(title)
                {
                    Busy = [new WriteKey(WriteAction.Checkout)],
                    ShowsSuccess = true,
                    ChangesStashes = mode == GitOperations.AutostashMode.Stash,
                    NeedsProfile = true,
                    IsNetwork = true,
                    MovesSubmodules = true,
                    Retry = new FetchRetry(
                        from, () => CheckoutPullRequestAsync(way, number, remote, title, mode, retry: true)),
                },
                async (ops, ct) =>
                {
                    await ops.FetchRefspecAsync(from, refspec, ct).ConfigureAwait(false);
                    await ops.CheckoutAsync(branch, mode, ct).ConfigureAwait(false);
                    return true;
                });
            refresh = result.Refresh;
            if (result.Done)
                _ = RelistRemoteTagsAsync([from], null);
            return result.Done;
        }
        finally
        {
            _ = ReleaseCheckoutAsync(checkout, refresh);
        }
    }

    /// <summary>A user fetch: a network operation (no profile needed, as on the Mac) with a success toast, after which
    /// Undo says why a fetch has nothing to undo; <paramref name="retry"/> runs it again once its host is trusted;
    /// <paramref name="busy"/> (Fetch All, a remote's Fetch) shows the Sync capsule's Fetch running
    /// (<see cref="WriteAction.Fetch"/>).</summary>
    private static RepoOperation FetchOperation(string title, FetchRetry retry, bool busy = false) =>
        new(title)
        {
            ShowsSuccess = true, IsNetwork = true, NotUndoable = UndoJournal.NotUndoable.Fetch.Reason(), Retry = retry,
            Busy = busy ? [new WriteKey(WriteAction.Fetch)] : [],
        };

    /// <summary>
    /// A user fetch failed because ssh does not know its host's key yet (never a changed key): its host (resolved off the
    /// UI thread when asked, null when no remote names an ssh host), its retry, which runs at most once and does
    /// nothing once the tab closed, and a key for its toast known at once: the host ssh named ("host:port"), else the
    /// remote whose host is resolved ("remote origin"). Raised just before that failure's <see cref="WriteFailed"/>, in
    /// the same call, so a listener pairs the two. UI thread.
    /// </summary>
    internal event Action<HostKeyTrust.Resolver, Func<Task>, string>? HostKeyUntrusted;

    /// <summary>
    /// Raises <see cref="HostKeyUntrusted"/> when <paramref name="operation"/> is a user fetch
    /// (<see cref="RepoOperation.Retry"/>) that failed on an unknown host key. The retry runs the fetch again as it was
    /// (a Fetch All in which one remote failed runs Fetch All again, as the Mac's trustHost does). The host is the one ssh named,
    /// else (the Mac's remoteHost, 7008-7023 at 24127bc) the ssh host of the failed remote's URL, of the fetch's own
    /// remote's, of the checked-out branch's upstream's remote's, else of the one remote with an ssh URL (several: the dialog lists them, no guess). UI thread.
    /// </summary>
    private void OfferHostKeyTrust(RepoOperation operation, Exception error)
    {
        if (operation.Retry is not { } retry || HostKeyUntrusted is null
            || !IsUnknownHostKey(error, out HostKeyTrust.Host? named, out string? failed))
            return;
        string? own = failed ?? retry.Remote;
        string? upstream = UpstreamRemote();
        string key = named is not null
            ? named.Name + ":" + named.Port?.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : "remote " + (own ?? upstream);
        bool ran = false;
        HostKeyUntrusted.Invoke(
            ct => named is not null
                ? Task.FromResult<IReadOnlyList<HostKeyTrust.RemoteHost>>([new(null, named)])
                : ResolveHostAsync(own, upstream, ct),
            () =>
            {
                if (ran || _disposed)
                    return Task.CompletedTask;
                ran = true;
                return retry.Run();
            },
            key);
    }

    /// <summary>The remote of the checked-out branch's upstream in the refs handed out; null without one. UI
    /// thread.</summary>
    private string? UpstreamRemote()
    {
        if (ShownRefs is not { } refs || refs.LocalBranches.FirstOrDefault(branch => branch.IsHead)?.Upstream is not { } upstream)
            return null;
        return refs.RemoteBranches.FirstOrDefault(branch => string.Equals(branch.Name, upstream, StringComparison.Ordinal))?.Remote;
    }

    /// <summary>
    /// The ssh host of the URL of <paramref name="own"/>, else <paramref name="upstream"/> (each remote's first fetch
    /// URL, <c>git remote get-url</c> with the read environment), as one guess with its remote's name. Neither has one:
    /// every other remote with an ssh URL, so exactly one is a guess and several are choices for the user (no default).
    /// Off the UI thread; empty when none has one, git is not resolved, or git fails (logged by kind only: a URL may
    /// hold a password). Throws <see cref="OperationCanceledException"/> when <paramref name="ct"/> is cancelled.
    /// </summary>
    private Task<IReadOnlyList<HostKeyTrust.RemoteHost>> ResolveHostAsync(string? own, string? upstream, CancellationToken ct) =>
        Task.Run<IReadOnlyList<HostKeyTrust.RemoteHost>>(async () =>
        {
            if (_runner is not { } runner || _base is null)
                return [];
            var found = new List<HostKeyTrust.RemoteHost>();
            try
            {
                Dictionary<string, string> env = await ReadEnvironmentAsync(_path, ct).ConfigureAwait(false);
                var tried = new HashSet<string>(StringComparer.Ordinal);
                foreach (string? name in new[] { own, upstream })
                {
                    if (name is not null && tried.Add(name)
                        && await RemoteHostAsync(runner, name, env, ct).ConfigureAwait(false) is { } host)
                        return [new(name, host)];
                }

                foreach (string name in await GitInvocation.RemoteNamesAsync(runner, _path, env, ct).ConfigureAwait(false))
                {
                    if (tried.Add(name) && await RemoteHostAsync(runner, name, env, ct).ConfigureAwait(false) is { } host)
                        found.Add(new(name, host));
                }
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                Trace.WriteLine($"Histq: host of the remotes not read: {FailureKind(error)}");
                return [];
            }

            return found;
        }, ct);

    /// <summary>The ssh host of <paramref name="remote"/>'s first fetch URL (as git rewrites it); null for another
    /// transport, a local path, or a name git does not know (raw: passed after <c>--end-of-options</c>).</summary>
    private async Task<HostKeyTrust.Host?> RemoteHostAsync(
        GitRunner runner, string remote, IReadOnlyDictionary<string, string> env, CancellationToken ct)
    {
        try
        {
            GitResult result = await runner.RunAsync(
                ["remote", "get-url", "--end-of-options", remote], _path, env, timeout: TimeSpan.FromSeconds(10), ct: ct)
                .ConfigureAwait(false);
            string url = result.Text.Split('\n')[0].Trim();
            return url.Length == 0 ? null : HostKeyTrust.HostFromRemoteUrl(url);
        }
        catch (GitError)
        {
            return null;
        }
    }

    /// <summary>
    /// Scans <paramref name="host"/>'s keys (<see cref="HostKeyTrust.ScanAsync"/>: ssh-keyscan of
    /// <see cref="SshTools.Default"/>, with the base environment git runs with) off the UI thread. Writes nothing. Throws
    /// what the scan throws (<see cref="HostKeyTrustError"/>, <see cref="GitError"/>, <see cref="OperationCanceledException"/>),
    /// and <see cref="InvalidOperationException"/> before git is resolved. Any thread.
    /// </summary>
    internal Task<HostKeyTrust.Scan> ScanHostKeyAsync(HostKeyTrust.Host host, CancellationToken ct)
    {
        IReadOnlyDictionary<string, string> @base = _base ?? throw new InvalidOperationException("git is not resolved yet");
        return Task.Run(() => new HostKeyTrust(@base).ScanAsync(host, ct), ct);
    }

    /// <summary>Appends <paramref name="scan"/>'s keys to <c>%USERPROFILE%\.ssh\known_hosts</c>
    /// (<see cref="HostKeyTrust.Trust"/>) off the UI thread; only on the user's Trust Host. Throws
    /// <see cref="HostKeyTrustError"/> (a changed key, a link) and writes nothing then. Any thread.</summary>
    internal static Task TrustHostKeyAsync(HostKeyTrust.Scan scan) => Task.Run(() => HostKeyTrust.Trust(scan));

    /// <summary>The time between two ticks at <paramref name="minutes"/> (an offered interval; a QA build's
    /// <c>-HistqAutoFetchSeconds</c> replaces it).</summary>
    private static TimeSpan AutoFetchPeriod(int minutes) =>
#if HISTQ_QA
        QaAutoFetch.Period ??
#endif
        TimeSpan.FromMinutes(minutes);

    /// <summary>From <see cref="Start"/> (any thread): follows the interval preference from now, and schedules the
    /// timer off the UI thread.</summary>
    private void StartAutoFetch()
    {
        WindowManager.PreferenceChanged += OnPreferenceChanged;
        _ = Task.Run(ScheduleAutoFetch);
    }

    /// <summary>From <see cref="Dispose"/>, after the session's token is cancelled: stops following the preference and
    /// stops the timer (a restart racing it sees the cancelled token and starts nothing). UI thread.</summary>
    private void StopAutoFetch()
    {
        WindowManager.PreferenceChanged -= OnPreferenceChanged;
        Interlocked.Exchange(ref _autoFetchTimer, null)?.Cancel();
    }

    /// <summary>A preference was written (the write worker): the interval's change restarts, starts or stops the
    /// timer.</summary>
    private void OnPreferenceChanged(PrefKey key)
    {
        if (key == PrefKey.AutoFetchMinutes)
            ScheduleAutoFetch();
    }

    /// <summary>
    /// Reads <see cref="PrefKey.AutoFetchMinutes"/> and, when the interval it gives changed (an offered value, else 0),
    /// stops the running timer and starts one at the new interval (none for 0). The read and the restart are one step
    /// under _autoFetchGate, so an older read never lands after a newer one. Off the UI thread; never throws.
    /// </summary>
    private void ScheduleAutoFetch()
    {
        try
        {
            lock (_autoFetchGate)
            {
                if (_cancel.IsCancellationRequested)
                    return;
                int stored = _preferences.Get<int>(PrefKey.AutoFetchMinutes);
                int minutes = OfferedAutoFetchMinutes.Contains(stored) ? stored : 0;
#if HISTQ_QA
                bool qaFirst = !_qaAutoFetchScheduled;
                _qaAutoFetchScheduled = true;
#endif
                if (minutes == _autoFetchMinutes)
                {
#if HISTQ_QA
                    if (qaFirst)
                        QaAutoFetch.Scheduled(_path, stored, null);
#endif
                    return;
                }

                _autoFetchMinutes = minutes;
                CancellationTokenSource? next = minutes > 0 ? new CancellationTokenSource() : null;
                Interlocked.Exchange(ref _autoFetchTimer, next)?.Cancel();
                if (next is null)
                {
#if HISTQ_QA
                    QaAutoFetch.Scheduled(_path, stored, null);
#endif
                    return;
                }

                // Dispose cancels the session's token before it takes the timer: either it took this one, or this
                // sees the token cancelled.
                if (_cancel.IsCancellationRequested)
                {
                    next.Cancel();
                    return;
                }

#if HISTQ_QA
                QaAutoFetch.Scheduled(_path, stored, AutoFetchPeriod(minutes));
#endif
                _ = AutoFetchLoopAsync(AutoFetchPeriod(minutes), next.Token);
            }
        }
        catch (Exception error)
        {
            CrashLog.Recovered("RepoTabSession.ScheduleAutoFetch (auto-fetch unchanged)", error);
        }
    }

    /// <summary>The timer: a tick every <paramref name="period"/> until <paramref name="ct"/> is cancelled, each on the
    /// UI thread (none before the session has its queue), the next wait starting once the tick ended. Worker
    /// thread.</summary>
    private async Task AutoFetchLoopAsync(TimeSpan period, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(period, ct).ConfigureAwait(false);
                DispatcherQueue? dispatcher;
                lock (_gate)
                    dispatcher = _dispatcher;
                if (dispatcher is null)
                    continue;
                var tick = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                if (!dispatcher.TryEnqueue(() => _ = TickAsync(tick, ct)))
                    return;
                await tick.Task.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>One tick on the UI thread: <see cref="AutoFetchAsync"/> unless the timer was stopped meanwhile;
    /// <paramref name="done"/> ends with it. Never throws.</summary>
    private async Task TickAsync(TaskCompletionSource done, CancellationToken ct)
    {
        try
        {
            if (!ct.IsCancellationRequested && !_disposed)
                await AutoFetchAsync();
        }
        catch (Exception error)
        {
            CrashLog.Recovered("RepoTabSession.AutoFetch (tick skipped)", error);
        }
        finally
        {
            done.TrySetResult();
        }
    }

    /// <summary>
    /// One automatic fetch (autoFetch at 24127bc): skipped while anything of this tab runs (<see cref="_running"/>, the
    /// Mac's <c>running</c> non-empty: a write, Check Remote Tags, an editor save, another auto-fetch); otherwise
    /// <see cref="BackgroundFetchAsync"/>, then the tags it listed go into <see cref="RemoteTags"/> (those of the
    /// remotes that fetched when others failed). A failure is only logged. UI thread; returns there.
    /// </summary>
    private async Task AutoFetchAsync()
    {
        if (_running.Count > 0)
        {
#if HISTQ_QA
            QaAutoFetch.Skipped(_path, "operation running");
#endif
            return;
        }

        // Shows as running (the footer's status), so a user write that waits behind it in the write lane does not
        // wait silently (the Mac's "Auto-fetch").
        RunningOperation running = BeginRunning("Auto-fetch");
        try
        {
#if HISTQ_QA
            QaAutoFetch.AutoFetchEvent? qaTick = await QaAutoFetch.BeginTickAsync(_path, _runner, _base);
            string? qaErrorKind = null;
            bool qaCancelled = false;
#endif
            IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>? tags;
            Dictionary<string, int> generations = new(_remoteTagsGeneration, StringComparer.Ordinal);
            try
            {
                tags = await BackgroundFetchAsync();
            }
            catch (Exception error)
            {
                if (error is not OperationCanceledException)
                    Trace.WriteLine($"Histq: auto-fetch failed: {NetworkFailure(error)}");
#if HISTQ_QA
                qaCancelled = error is OperationCanceledException;
                qaErrorKind = NetworkFailure(error);
#endif
                // The other remotes were fetched.
                tags = (error as RemoteFetchFailure)?.Tags;
            }

#if HISTQ_QA
            string? qaSkipped =
                qaCancelled ? "cancelled" : tags is null && qaErrorKind is null ? "git not resolved" : null;
            await QaAutoFetch.EndTickAsync(qaTick, _path, _runner, _base, qaSkipped, qaErrorKind);
#endif
            if (tags is not null)
            {
                MergeRemoteTags(tags, generations);
                // A pull request opened meanwhile gets its graph chip, only in the shown tab (RepoSession.swift 1839 at
                // 76522de).
                RefreshHostingAfterFetch(autoFetch: true);
            }
        }
        finally
        {
            EndRunning(running);
        }
    }

    /// <summary>
    /// <see cref="GitOperations.BackgroundFetchAllAsync"/> for this tab (the static autoFetch at 24127bc), off the UI
    /// thread: once the profile is resolved (awaited here, before the write lane), with <see cref="BackgroundNetwork"/>
    /// and <see cref="PrefKey.PruneOnFetch"/>; then the refresh of the status and the refs, held while the tab is
    /// hidden, after it fetched or after some remotes failed (<see cref="RemoteFetchFailure"/>: the others were
    /// fetched), never after a tick that fetched nothing (a <c>BackgroundFetchError</c>, a failed listing, the tab
    /// closing), as the Mac's autoFetch returns before its refresh then (RepoSession.swift 1890-1918 at d4ecc67; M5
    /// follow-up). No own-change mark on the watcher (the Mac's autoFetch marks none): outside changes made during the
    /// fetch still come in. Null when git is not resolved yet (nothing ran). The tab closing cancels it while it waits
    /// for the lane, never a running git.
    /// </summary>
    private Task<IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>?> BackgroundFetchAsync() =>
        Task.Run<IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>?>(async () =>
        {
            CancellationToken ct = _cancel.Token;
            await ProfileResolved.WaitAsync(ct).ConfigureAwait(false);
            if (await BackgroundNetwork().ConfigureAwait(false) is not { } network)
                return null;
            bool prune = _preferences.Get<bool>(PrefKey.PruneOnFetch);
            IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> tags;
            try
            {
                tags = await GitOperations.BackgroundFetchAllAsync(
                    prune, network.Profile, network.Base, network.Runner, _path, network.Credentials, ct: ct)
                    .ConfigureAwait(false);
            }
            catch (RemoteFetchFailure)
            {
                Request(load: true, worktrees: true, status: true, holdWhileHidden: true);
                throw;
            }

            Request(load: true, worktrees: true, status: true, holdWhileHidden: true);
            return tags;
        }, CancellationToken.None);

    /// <summary>What a background network command of this tab runs with: the session's runner and base environment
    /// (null until git is resolved), the tab's profile as the writes use it now and its account tokens
    /// (<see cref="HostingTokens.CredentialsAsync"/>, read for each call, never kept). Off the UI thread, after
    /// <see cref="ProfileResolved"/>; never inside the write lane.</summary>
    private async Task<(GitRunner Runner, IReadOnlyDictionary<string, string> Base, Profile? Profile,
        IReadOnlyList<GitCredential> Credentials)?> BackgroundNetwork()
    {
        if (_runner is not { } runner || _base is not { } @base)
            return null;
        Profile? profile;
        ProfileLibrary? library;
        lock (_gate)
        {
            profile = _profile;
            library = _profiles;
        }

        IReadOnlyList<GitCredential> credentials = library is null
            ? []
            : await HostingTokens.CredentialsAsync(profile, library.Credentials).ConfigureAwait(false);
        return (runner, @base, profile, credentials);
    }

    /// <summary>Refs were handed out (the drain): the remotes' names are read again (as the Mac reads them with the
    /// refs), and on the first refs every remote's tags are listed once, in the background, while auto-fetch is on
    /// (listRemoteTagsOnOpen at 24127bc). UI thread.</summary>
    private void ListRemoteTagsOnOpen()
    {
        _ = ReadRemoteNamesAsync();
        if (_listedRemoteTagsOnOpen)
            return;
        _listedRemoteTagsOnOpen = true;
        _ = ListRemoteTagsOnOpenAsync();
    }

    /// <summary>
    /// <see cref="GitOperations.BackgroundRemoteTagsAsync"/> off the UI thread, when <see cref="PrefKey.AutoFetchMinutes"/>
    /// is an offered interval (read there), once the profile is resolved, with <see cref="BackgroundNetwork"/>; its tags
    /// go into <see cref="RemoteTags"/>. The tab closing stops it. A failure is only logged. UI thread; returns there;
    /// never throws.
    /// </summary>
    private async Task ListRemoteTagsOnOpenAsync()
    {
        try
        {
            Dictionary<string, int> generations = new(_remoteTagsGeneration, StringComparer.Ordinal);
            IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>? tags =
                await Task.Run<IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>?>(async () =>
                {
                    CancellationToken ct = _cancel.Token;
                    if (!OfferedAutoFetchMinutes.Contains(_preferences.Get<int>(PrefKey.AutoFetchMinutes)))
                        return null;
                    await ProfileResolved.WaitAsync(ct).ConfigureAwait(false);
                    if (await BackgroundNetwork().ConfigureAwait(false) is not { } network)
                        return null;
                    return await GitOperations.BackgroundRemoteTagsAsync(
                        network.Profile, network.Base, network.Runner, _path, network.Credentials, ct: ct)
                        .ConfigureAwait(false);
                }, CancellationToken.None);
            if (tags is not null)
                MergeRemoteTags(tags, generations);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception error)
        {
            Trace.WriteLine($"Histq: remote tags on open failed: {NetworkFailure(error)}");
        }
    }

    /// <summary>Each remote of <paramref name="tags"/> takes its new listing in <see cref="RemoteTags"/> (the others
    /// keep theirs; a remote the last read of the names no longer has is left out, and so is one whose generation moved
    /// since <paramref name="generations"/> was taken as the background listing started: a newer listing started, or
    /// this tab changed its state meanwhile), then <see cref="RemoteTagsChanged"/>; nothing once the tab closed. A
    /// remote that takes its listing bumps its generation, so a listing that started before this one is dropped. UI
    /// thread.</summary>
    private void MergeRemoteTags(
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> tags, IReadOnlyDictionary<string, int> generations)
    {
        if (_disposed || tags.Count == 0)
            return;
        foreach (var (remote, listed) in tags)
        {
            if (_remoteNames is { } names && !names.Contains(remote, StringComparer.Ordinal))
                continue;
            if (RemoteTagsGenerationOf(remote) != generations.GetValueOrDefault(remote))
                continue;
            BumpRemoteTagsGeneration(remote);
            _remoteTags[remote] = listed;
            _remoteTagsUnlistable.Remove(remote);
            _remoteTagsFailed.Remove(remote);
        }

        RaiseRemoteTagsChanged();
    }

    /// <summary>Bumps <paramref name="remote"/>'s generation and returns the new one. UI thread.</summary>
    private int BumpRemoteTagsGeneration(string remote)
    {
        int next = RemoteTagsGenerationOf(remote) + 1;
        _remoteTagsGeneration[remote] = next;
        return next;
    }

    private void RaiseRemoteTagsChanged()
    {
        if (_disposed)
            return;
        try
        {
            RemoteTagsChanged?.Invoke();
        }
        catch (Exception error)
        {
            CrashLog.Recovered("RepoTabSession.RemoteTagsChanged", error);
        }
    }

    /// <summary>
    /// Reads the repo's remotes (<c>git remote</c>, the read environment) and their fetch URLs (<c>git remote -v</c>,
    /// <see cref="RemoteUrlOf"/>) off the UI thread, then keeps them in <see cref="RemoteNames"/> and drops the
    /// remote-tags state of the remotes that are gone (removed or renamed from a terminal). One read at a time; one
    /// asked meanwhile runs after it. A failure keeps the last names and URLs (logged). UI thread; returns there; never
    /// throws.
    /// </summary>
    private async Task ReadRemoteNamesAsync()
    {
        if (_remoteNamesReading)
        {
            _remoteNamesAgain = true;
            return;
        }

        _remoteNamesReading = true;
        try
        {
            do
            {
                _remoteNamesAgain = false;
                (IReadOnlyList<string> Names, IReadOnlyDictionary<string, string>? Urls)? read = await Task.Run(async () =>
                {
                    CancellationToken ct = _cancel.Token;
                    if (_runner is not { } runner)
                        return ((IReadOnlyList<string>, IReadOnlyDictionary<string, string>?)?)null;
                    Dictionary<string, string> env = await ReadEnvironmentAsync(_path, ct).ConfigureAwait(false);
                    IReadOnlyList<string> names = await GitInvocation.RemoteNamesAsync(runner, _path, env, ct).ConfigureAwait(false);
                    // The Remote card's menus show and copy them (RemoteUrlOf).
                    return (names, await ReadRemoteUrlsAsync(runner, env, ct).ConfigureAwait(false));
                }, CancellationToken.None);
                if (read is { } got)
                {
                    if (got.Urls is not null && !_disposed)
                        _remoteUrls = got.Urls;
                    SetRemoteNames(got.Names);
                    // Also when only a URL changed (SetRemoteNames then changes nothing).
                    UpdateHosting();
                }
            }
            while (_remoteNamesAgain && !_disposed);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception error)
        {
            Trace.WriteLine($"Histq: remote names not read: {FailureKind(error)}");
        }
        finally
        {
            _remoteNamesReading = false;
        }
    }

    /// <summary><see cref="RemoteNames"/> becomes <paramref name="names"/>; the state of a remote no longer there goes
    /// (the Mac drops it as it reads the remotes). <see cref="RemoteTagsChanged"/> when something changed. UI
    /// thread.</summary>
    private void SetRemoteNames(IReadOnlyList<string> names)
    {
        if (_disposed || (_remoteNames is { } known && known.SequenceEqual(names, StringComparer.Ordinal)))
            return;
        _remoteNames = names;
        var kept = names.ToHashSet(StringComparer.Ordinal);
        foreach (string gone in _remoteTags.Keys.Where(remote => !kept.Contains(remote)).ToList())
            _remoteTags.Remove(gone);
        // A listing of a gone remote that is still running never lands (a remote added again under its name is new).
        foreach (string gone in _remoteTagsGeneration.Keys.Where(remote => !kept.Contains(remote)).ToList())
            BumpRemoteTagsGeneration(gone);
        _remoteTagsUnlistable.IntersectWith(kept);
        _remoteTagsFailed.IntersectWith(kept);
        RaiseRemoteTagsChanged();
    }

    /// <summary>A listing that runs as a network write does (the profile's account tokens through the gate), never in
    /// the write lane and never refused for a missing profile (as the Mac's listRemoteTags).</summary>
    private static readonly RepoOperation RemoteTagsListing = new("List remote tags") { IsNetwork = true };

    /// <summary>
    /// The listing after a user fetch (noteRemoteTags at 24127bc): <see cref="ListRemoteTagsAsync"/> of
    /// <paramref name="names"/> (null: the remotes Fetch All goes through, but <paramref name="skipped"/>, those whose
    /// fetch failed); a failure is only logged. UI thread; returns there; never throws.
    /// </summary>
    private async Task RelistRemoteTagsAsync(IReadOnlyList<string>? names, IReadOnlySet<string>? skipped)
    {
        try
        {
            List<RemoteFetchFailure.Failure> failures = await ListRemoteTagsAsync(names, all: false, skipped);
            if (failures.Count > 0)
                Trace.WriteLine($"Histq: remote tags after a fetch failed: {NetworkFailure(new RemoteFetchFailure(failures))}");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception error)
        {
            Trace.WriteLine($"Histq: remote tags after a fetch failed: {NetworkFailure(error)}");
        }
    }

    /// <summary>
    /// Lists the tags of each of <paramref name="names"/> (null: every remote with <paramref name="all"/>, else the
    /// remotes Fetch All goes through), but <paramref name="skipped"/>, one remote after the other (listRemoteTags at
    /// 24127bc), off the UI thread once the profile is resolved, with <see cref="GitOperations.RemoteTagsAsync"/> of a
    /// network operation's <see cref="GitOperations"/>: through the token gate, never in the write lane. The remotes'
    /// names are read first (<see cref="SetRemoteNames"/>); a name that is no remote is left out. Each remote shows as
    /// loading (<see cref="RemoteTagsLoading"/>) until its listing ends; then it takes the new listing, or is unknown
    /// when it pushes elsewhere than it fetches (<see cref="RemoteTagsUnlistable"/>) or its listing failed (returned).
    /// The generation guard (remoteTagsGeneration, 6fd6694): each remote's listing takes a new generation as its git
    /// starts (<see cref="RemoteTagsGenerationOf"/>); its result is dropped, with no state change and no failure, when
    /// the remote's generation moved meanwhile (a newer listing started, or this tab changed or dropped its state), so
    /// an older listing never overwrites a newer one. <see cref="RemoteTagsListed"/> after each remote. Throws when the
    /// remotes cannot be read, or a cancellation once the tab closed. UI thread; returns there.
    /// </summary>
    private async Task<List<RemoteFetchFailure.Failure>> ListRemoteTagsAsync(
        IReadOnlyList<string>? names, bool all, IReadOnlySet<string>? skipped)
    {
        var failures = new List<RemoteFetchFailure.Failure>();
        if (_disposed || names is { Count: 0 })
            return failures;
        CancellationToken ct = _cancel.Token;
        (GitOperations ops, IReadOnlyList<string> remotes, IReadOnlyList<string> targets) = await Task.Run(async () =>
        {
            await ProfileResolved.WaitAsync(ct).ConfigureAwait(false);
            GitOperations operations = await WriteOperationsAsync(RemoteTagsListing).ConfigureAwait(false);
            IReadOnlyList<string> known = await GitInvocation.RemoteNamesAsync(
                operations.Runner, operations.Cwd, operations.Env, ct).ConfigureAwait(false);
            IReadOnlyList<string> wanted = names ?? (all
                ? known
                : await GitOperations.FetchAllRemotesAsync(operations.Runner, operations.Cwd, operations.Env, ct)
                    .ConfigureAwait(false));
            return (operations, known, wanted);
        }, CancellationToken.None);
        if (_disposed)
            return failures;
        SetRemoteNames(remotes);
        List<string> listing = [.. targets.Distinct(StringComparer.Ordinal).Where(remote =>
            remotes.Contains(remote, StringComparer.Ordinal) && skipped?.Contains(remote) != true)];
        foreach (string remote in listing)
            _remoteTagsListing[remote] = _remoteTagsListing.GetValueOrDefault(remote) + 1;
        if (listing.Count > 0)
            RaiseRemoteTagsChanged();
        int ended = 0;
        try
        {
            foreach (string remote in listing)
            {
                IReadOnlyDictionary<string, string>? tags = null;
                Exception? failure = null;
                // This listing of the remote starts now: any listing of it that started before is older.
                int generation = BumpRemoteTagsGeneration(remote);
                try
                {
                    tags = await Task.Run(() => ops.RemoteTagsAsync(remote, ct: ct), CancellationToken.None);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception error)
                {
                    Trace.WriteLine($"Histq: remote tags failed: {FailureKind(error)}");
                    failure = error;
                }

                EndListing(remote);
                ended++;
                if (_disposed)
                    return failures;
                // Gone meanwhile (a read of the names after the start): its state was dropped. Or a newer listing
                // started, or this tab changed or dropped the remote's state meanwhile: the result is older, dropped.
                if ((_remoteNames is { } known && !known.Contains(remote, StringComparer.Ordinal))
                    || RemoteTagsGenerationOf(remote) != generation)
                {
                    RaiseRemoteTagsChanged();
                    RaiseRemoteTagsListed(remote, generation, landed: false);
                    continue;
                }

                if (failure is not null)
                {
                    failures.Add(new RemoteFetchFailure.Failure(remote, failure));
                    _remoteTags.Remove(remote);
                    _remoteTagsFailed.Add(remote);
                }
                else if (tags is null)
                {
                    _remoteTags.Remove(remote);
                    _remoteTagsUnlistable.Add(remote);
                    _remoteTagsFailed.Remove(remote);
                }
                else
                {
                    _remoteTags[remote] = tags;
                    _remoteTagsUnlistable.Remove(remote);
                    _remoteTagsFailed.Remove(remote);
                }

                RaiseRemoteTagsChanged();
                RaiseRemoteTagsListed(remote, generation, landed: true);
            }
        }
        finally
        {
            // A cancellation (the tab closed) leaves no remote counted as loading.
            foreach (string remote in listing.Skip(ended))
                EndListing(remote);
        }

        return failures;
    }

    private void RaiseRemoteTagsListed(string remote, int generation, bool landed)
    {
        if (_disposed)
            return;
        try
        {
            RemoteTagsListed?.Invoke(remote, generation, landed);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("RepoTabSession.RemoteTagsListed", error);
        }
    }

    /// <summary>One listing of <paramref name="remote"/> ended (UI thread).</summary>
    private void EndListing(string remote)
    {
        int left = _remoteTagsListing.GetValueOrDefault(remote) - 1;
        if (left > 0)
            _remoteTagsListing[remote] = left;
        else
            _remoteTagsListing.Remove(remote);
    }

    /// <summary>A background network failure for the log: its kind, and each failed remote's for a
    /// <see cref="RemoteFetchFailure"/>. Never git's words or a remote's name or URL (a URL may carry a password).</summary>
    private static string NetworkFailure(Exception error) => error switch
    {
        RemoteFetchFailure failure => "remotes failed: " + string.Join(", ", failure.Failures.Select(item => FailureKind(item.Error))),
        _ => FailureKind(error),
    };

    private static string FailureKind(Exception error) => error switch
    {
        GitError git => "GitError." + git.Kind,
        NetworkTokenWithheld withheld => "NetworkTokenWithheld." + withheld.Reason.GetType().Name,
        _ => error.GetType().Name,
    };
}

/// <summary>A user fetch's own remote (null for Fetch All) and the call that runs it again, as it was
/// (<see cref="RepoOperation.Retry"/>).</summary>
internal sealed record FetchRetry(string? Remote, Func<Task<bool>> Run);

/// <summary>The Tags card's filter (TagsFilter at 24127bc): every tag, the local tags no remote has, or the tags only a
/// remote has (<see cref="TagRemoteStatus"/>).</summary>
internal enum TagsFilter
{
    All,
    LocalOnly,
    RemoteOnly,
}

/// <summary>Where a remote's tags stand (<see cref="RepoTabSession.RemoteTagsStateOf"/>).</summary>
internal enum RemoteTagsState
{
    /// <summary>Never listed (or the remote is new): its tags are unknown.</summary>
    Unknown,

    /// <summary>A listing of it runs; its previous listing, if any, stays meanwhile.</summary>
    Loading,

    Loaded,

    /// <summary>Its last user-triggered listing failed: unknown.</summary>
    Failed,

    /// <summary>It pushes elsewhere than it fetches: its listing would not say what a push finds there.</summary>
    Unlistable,
}
