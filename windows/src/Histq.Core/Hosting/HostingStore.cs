// One repo tab's code host side, behind the sidebar's PRs tab and the graph's PR chips: which hosted repository the
// tab's remotes name, with the tab profile's account and token, and its four lists (My PRs, Review requested, All open,
// Issues assigned to me), kept between visits of the tab. The repo tab drives it while it shows (`WatchAsync`): a first
// load for the chips, a load when the window shows again and the last one is older than `StaleAfter`, one after each
// fetch (`RefreshNow`), and one every `RefreshInterval` only while the PRs tab shows; none once the repo tab closes or
// there is no connected account. The token is read through the caller's seam and only lives inside the provider client
// (IHostingProvider), never in the store's state; the account is picked by the remote's own host, so a token only ever
// goes to the host it belongs to.
//
// Ported from GitHubStore.swift at 76522de. Differences from the Swift type:
// - Histq.Core has no UI thread: the store is not bound to one (the Mac's is main-actor). Its state is read and written
//   under a lock, every request runs off the caller's thread, and `Changed` is raised on whatever thread made the
//   change (a thread-pool thread for a read's answer): the App marshals it to its UI thread and reads the properties
//   there. A late answer of an older resolve or refresh is dropped by generation, as on the Mac.
// - The token comes from an injected seam (HostingAccessToken: the App's HostingTokens.AccessTokenAsync); a null token
//   from it is HostingError Unauthorized (`TokenProvider`, also for other API callers), and the client is built by
//   HostingProviders.ForAsync through an injectable HttpClient. A kind whose client is not ported yet reads as a
//   missing token (NotConnected with the account) until its phase lands. A Bitbucket Data Center client reads its
//   version (CurrentUserAsync) before the tab connects, as the Mac's makeClient does; a failed read is ignored.
// - The polling wait and the clock are injected (`sleep`, `now`), so tests never sleep; which lists the sidebar shows
//   is an injected function (the Mac reads `SidebarSections.current`).
// - `WatchAsync` takes the cancellation token the Mac's `.task(id:)` cancellation stands for and returns quietly when it
//   is cancelled; `RefreshIfStale` and `RefreshNow` return their task (the Mac's fire and forget), which never faults.
// - The Mac's `isStub` flag is a StubHost on the Source (the App's QA stub gives its client and repository).
// - The PR chip is a PullRequestChip (the Mac's App-side `RefBadge.PullRequest`); HostedRow, ChecksState and the list,
//   connection and list state types are top-level or nested types of this file.
// - Left to the App: the cards' collapsed sections, the lists' SF Symbol names, the merge method picker's order
//   (`mergeMethods`), and the timing log lines (`UITiming.content`). A check-runs failure is traced by its kind only.
using System.Diagnostics;

namespace Histq.Core;

/// <summary>
/// Hands out the access token of <paramref name="account"/> of profile <paramref name="profileId"/>
/// (<paramref name="rejected"/>: the token a 401 just refused, else null); null when no token is stored. May throw
/// <see cref="RefresherError"/> (an OAuth sign-in that cannot be renewed). The App's
/// <c>HostingTokens.AccessTokenAsync</c>; never logged.
/// </summary>
public delegate Task<string?> HostingAccessToken(
    HostingAccount account, Guid profileId, string? rejected, CancellationToken cancellationToken);

/// <summary>A list of the PRs tab (the Mac <c>HostingStore.List</c>; raw values in
/// <see cref="HostingLists"/>).</summary>
public enum HostingList
{
    Mine,
    ReviewRequested,
    AllOpen,
    Assigned,
}

/// <summary>The Mac members of <see cref="HostingList"/>.</summary>
public static class HostingLists
{
    /// <summary>Every list, in the Mac's order.</summary>
    public static IReadOnlyList<HostingList> All { get; } =
        [HostingList.Mine, HostingList.ReviewRequested, HostingList.AllOpen, HostingList.Assigned];

    extension(HostingList list)
    {
        /// <summary><c>mine</c>, <c>reviewRequested</c>, <c>allOpen</c> or <c>assigned</c>.</summary>
        public string RawValue => list switch
        {
            HostingList.Mine => "mine",
            HostingList.ReviewRequested => "reviewRequested",
            HostingList.AllOpen => "allOpen",
            _ => "assigned",
        };

        public string Title => list switch
        {
            HostingList.Mine => "My PRs",
            HostingList.ReviewRequested => "Review requested",
            HostingList.AllOpen => "All open",
            _ => "Issues",
        };

        public string EmptyText => list switch
        {
            HostingList.Mine => "No open pull requests of yours",
            HostingList.ReviewRequested => "No review requests",
            HostingList.AllOpen => "No open pull requests",
            _ => "No open issues assigned to you",
        };
    }
}

/// <summary>Whether the tab has a hosted repository to read, and why not.</summary>
public abstract record HostingConnection
{
    private HostingConnection()
    {
    }

    /// <summary>The profiles, the remotes or the token are still being read.</summary>
    public sealed record Resolving : HostingConnection;

    /// <summary>No profile, no account on it, or (<paramref name="Account"/> set) its token is not stored: the Connect
    /// card.</summary>
    public sealed record NotConnected(HostingAccount? Account) : HostingConnection;

    /// <summary>Connected, but no remote of the repo is on an account's host (<paramref name="Host"/>: the profile's
    /// first account's).</summary>
    public sealed record NoRemote(string Host) : HostingConnection;

    public sealed record Connected(HostedRepository Repository) : HostingConnection;
}

/// <summary>Why a list could not be read; <paramref name="Reconnect"/> when the host refused the token.</summary>
public sealed record HostingListError(string Message, bool Reconnect);

/// <summary>A list's rows (null until the first read) and the last read's error, shown above the rows it kept. Equal
/// when the rows are equal one by one and the errors are equal.</summary>
public sealed record HostingListState(IReadOnlyList<HostedRow>? Rows = null, HostingListError? Error = null)
{
    public bool Equals(HostingListState? other) =>
        other is not null && SequenceEquality.Equal(Rows, other.Rows) && Equals(Error, other.Error);

    public override int GetHashCode() => HashCode.Combine(Rows?.Count, Error);
}

/// <summary>A row of the PRs tab: a pull request or an issue, as much of it as the row draws.
/// <paramref name="AuthorAvatarURL"/> is the API's avatar URL of the author; <paramref name="HeadSHA"/> a pull
/// request's head commit, whose check runs give the row's checks state (null for an issue, or a search hit that is not
/// in the All open list).</summary>
public sealed record HostedRow(
    HostedItem Item, string Title, string? AuthorLogin, long? AuthorID, string? AuthorAvatarURL, bool IsDraft,
    string? HeadSHA)
{
    public int Number => Item.Number;

    public static HostedRow FromPull(HostedPullRequest pull)
    {
        ArgumentNullException.ThrowIfNull(pull);
        return new(
            new HostedItem.PullRequest(pull.Number), pull.Title, pull.User?.Login, pull.User?.Id, pull.User?.AvatarURL,
            pull.Draft ?? false, pull.Head.Sha);
    }

    /// <summary>A search hit (issue-shaped): <paramref name="pull"/>, when All open has it, gives the head commit and
    /// the draft flag the hit lacks.</summary>
    public static HostedRow FromSearchHit(HostedIssue hit, HostedPullRequest? pull)
    {
        ArgumentNullException.ThrowIfNull(hit);
        HostedItem item = hit.IsPullRequest ? new HostedItem.PullRequest(hit.Number) : new HostedItem.Issue(hit.Number);
        return new(
            item, hit.Title, hit.User?.Login, hit.User?.Id, hit.User?.AvatarURL, hit.Draft ?? pull?.Draft ?? false,
            pull?.Head.Sha);
    }
}

/// <summary>A pull request's check runs, summed up (<see cref="ChecksStates.From"/>).</summary>
public enum ChecksState
{
    Success,
    Failure,
    Pending,
}

public static class ChecksStates
{
    private static readonly HashSet<string> Failed =
        new(["failure", "timed_out", "cancelled", "action_required", "startup_failure"], StringComparer.Ordinal);

    /// <summary>Any failed run fails, else any unfinished one is pending, else success; null when the commit has no
    /// check runs.</summary>
    public static ChecksState? From(IReadOnlyList<HostedCheckRun> runs)
    {
        ArgumentNullException.ThrowIfNull(runs);
        if (runs.Count == 0)
            return null;
        if (runs.Any(run => Failed.Contains(run.Conclusion ?? "")))
            return ChecksState.Failure;
        return runs.Any(run => run.Status != "completed") ? ChecksState.Pending : ChecksState.Success;
    }
}

/// <summary>The graph's chip of an open pull request on its head branch: <paramref name="Base"/> is the base branch's
/// remote-tracking name (<c>origin/main</c>), <paramref name="NumberPrefix"/> what goes before the number (<c>#</c>, or
/// <c>!</c> on GitLab and Azure DevOps).</summary>
public sealed record PullRequestChip(int Number, bool IsDraft, string Base, string NumberPrefix);

/// <summary>A remote of the tab's repository and its fetch URL (which may hold a password: its text leaves out the URL's
/// userinfo).</summary>
public sealed record HostingRemote(string Name, string Url)
{
    public override string ToString() =>
        $"HostingRemote {{ Name = {Name}, Url = {DisplayText.RedactUrlCredentials(Url)} }}";
}

/// <summary>
/// One repo tab's hosted repository and its PR lists. Thread-safe; never assumes a UI thread: <see cref="Changed"/> is
/// raised on the thread that made the change, usually a thread-pool thread.
/// </summary>
public sealed class HostingStore
{
    /// <summary>The lists' refresh while the PRs tab shows.</summary>
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(120);

    /// <summary>A visit of the PRs tab (or the app becoming active) reloads lists older than this.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(30);

    /// <summary>The most head commits whose check runs one refresh reads (one request each): My PRs and Review
    /// requested first, then All open from the top.</summary>
    public const int MaxCheckedCommits = 20;

    private readonly HostingAccessToken _accessToken;
    private readonly HttpClient? _http;
    private readonly Func<IReadOnlyCollection<HostingList>> _shownLists;
    private readonly Func<DateTimeOffset> _now;
    private readonly Func<TimeSpan, CancellationToken, Task> _sleep;
    private readonly Lock _lock = new();

    // Everything below is read and written under _lock. The collections are snapshots: replaced, never changed.
    private HostingConnection _connection = new HostingConnection.Resolving();
    private IReadOnlyDictionary<HostingList, HostingListState> _lists = new Dictionary<HostingList, HostingListState>();
    private IReadOnlyDictionary<string, ChecksState> _checks = new Dictionary<string, ChecksState>();
    private IReadOnlyDictionary<string, PullRequestChip> _branchPullRequests = new Dictionary<string, PullRequestChip>();
    private IReadOnlyDictionary<int, HostedPullRequest> _openPulls = new Dictionary<int, HostedPullRequest>();
    private string? _actionNotice;
    private IHostingProvider? _client;

    /// <summary>The source <see cref="_client"/>'s token was read for, without the polling flags: the same one again
    /// keeps the client, so the window showing or the PRs tab opening does not read the token.</summary>
    private Source? _clientSource;

    /// <summary>The profile, account and repository the lists belong to; another one clears them.</summary>
    private Identity? _identity;

    /// <summary>Bumped by every resolve and refresh: a late answer of an older one is dropped.</summary>
    private int _resolveGeneration;

    private int _refreshGeneration;
    private DateTimeOffset? _lastRefresh;

    /// <summary>After a rate limit: no request before this.</summary>
    private DateTimeOffset? _pausedUntil;

    /// <summary>Head commits whose checks all passed: not read again. A failure is read again, since a re-run on the
    /// same head may pass.</summary>
    private readonly HashSet<string> _settledChecks = new(StringComparer.Ordinal);

    /// <summary>A refresh started outside <see cref="WatchAsync"/>; cancelled by the next one and by
    /// <see cref="Stop"/>. Never disposed (no timer, no link), so cancelling a finished one is safe.</summary>
    private CancellationTokenSource? _refreshCancel;

    /// <summary>Some state changed since <see cref="Changed"/> was last raised.</summary>
    private bool _dirty;

    /// <summary>
    /// A store that reads tokens through <paramref name="accessToken"/> and sends every request through
    /// <paramref name="client"/> (default <see cref="HostingHttp.Client"/>). <paramref name="shownLists"/> tells which
    /// lists the sidebar shows at each refresh (default all four); <paramref name="now"/> is the clock (default
    /// <see cref="DateTimeOffset.UtcNow"/>) and <paramref name="sleep"/> the wait between polls (default
    /// <see cref="Task.Delay(TimeSpan, CancellationToken)"/>).
    /// </summary>
    public HostingStore(
        HostingAccessToken accessToken, HttpClient? client = null,
        Func<IReadOnlyCollection<HostingList>>? shownLists = null, Func<DateTimeOffset>? now = null,
        Func<TimeSpan, CancellationToken, Task>? sleep = null)
    {
        ArgumentNullException.ThrowIfNull(accessToken);
        _accessToken = accessToken;
        _http = client;
        _shownLists = shownLists ?? (() => HostingLists.All);
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _sleep = sleep ?? ((delay, token) => Task.Delay(delay, token));
    }

    /// <summary>Raised after the connection, a list, a checks state, the chips or the action notice changed, on the
    /// thread that changed it (often a thread-pool thread): read the properties again (on the UI thread).
    /// <see cref="OpenPulls"/> raises nothing.</summary>
    public event Action? Changed;

    /// <summary>What <see cref="WatchAsync"/> resolves from: any change restarts it (the Mac's <c>.task(id:)</c> key).
    /// Equal when every value is equal, the accounts and remotes one by one.</summary>
    /// <param name="ProfilesLoaded">The profiles were read (or failed to: then no profile).</param>
    /// <param name="Remotes">The tab's remotes in git's order; <paramref name="RemotesKnown"/> false until the first
    /// refs read has listed them.</param>
    /// <param name="SettingsOpen">Settings closing resolves again: a reconnect of the same account changes no other
    /// value, only the token.</param>
    /// <param name="WindowVisible">The window shows on screen: no refresh while it is hidden, minimized or covered, and
    /// one (when stale) as it shows again.</param>
    /// <param name="ListsShown">The sidebar shows the PRs tab: only then do the lists refresh every
    /// <see cref="RefreshInterval"/>.</param>
    /// <param name="IsShown">The repo tab is the shown one: a kept-alive tab that is not shown does not refresh, and
    /// refreshes (when stale) as it shows again.</param>
    /// <param name="Stub">The QA stub's client and repository (the Mac's <c>isStub</c>): no profile or token is
    /// read.</param>
    public sealed record Source(
        bool ProfilesLoaded, Guid? ProfileId, IReadOnlyList<HostingAccount> Accounts,
        IReadOnlyList<HostingRemote> Remotes, bool RemotesKnown, bool SettingsOpen, bool WindowVisible, bool ListsShown,
        bool IsShown, StubHost? Stub = null)
    {
        /// <summary>The source without what only decides the polling (<see cref="WindowVisible"/>,
        /// <see cref="ListsShown"/>, <see cref="IsShown"/>).</summary>
        public Source WithoutPolling => this with { WindowVisible = false, ListsShown = false, IsShown = false };

        public bool Equals(Source? other) =>
            other is not null && ProfilesLoaded == other.ProfilesLoaded && ProfileId == other.ProfileId
            && Accounts.SequenceEqual(other.Accounts) && Remotes.SequenceEqual(other.Remotes)
            && RemotesKnown == other.RemotesKnown && SettingsOpen == other.SettingsOpen
            && WindowVisible == other.WindowVisible && ListsShown == other.ListsShown && IsShown == other.IsShown
            && Equals(Stub, other.Stub);

        public override int GetHashCode() =>
            HashCode.Combine(ProfilesLoaded, ProfileId, Accounts.Count, Remotes.Count, RemotesKnown, SettingsOpen, Stub);
    }

    /// <summary>The QA stub's client and the repository it serves, read through <paramref name="Remote"/>.</summary>
    public sealed record StubHost(IHostingProvider Client, HostedRepository Repository, string Remote = "origin");

    /// <summary>The profile, account and repository the lists belong to, and the remote whose URL names the repository
    /// (a pull request's Checkout fetches from it).</summary>
    private sealed record Identity(Guid? ProfileId, HostingAccount? Account, HostedRepository Repository, string Remote);

    /// <summary>One read's value or its failure.</summary>
    private readonly record struct Outcome<T>(T? Value, Exception? Error);

    // State

    public HostingConnection Connection
    {
        get
        {
            lock (_lock)
                return _connection;
        }
    }

    public IReadOnlyDictionary<HostingList, HostingListState> Lists
    {
        get
        {
            lock (_lock)
                return _lists;
        }
    }

    /// <summary>The checks state by head commit; absent while unknown or when the commit has no check runs.</summary>
    public IReadOnlyDictionary<string, ChecksState> Checks
    {
        get
        {
            lock (_lock)
                return _checks;
        }
    }

    /// <summary>The open pull requests whose head branch is in the tab's repository, by that branch's remote-tracking
    /// name on the hosted remote (<c>origin/feature</c>): the graph's PR chips. A fork's pull request is left out: its
    /// head is in another repository, so a branch of the same name here is not its head.</summary>
    public IReadOnlyDictionary<string, PullRequestChip> BranchPullRequests
    {
        get
        {
            lock (_lock)
                return _branchPullRequests;
        }
    }

    /// <summary>The All open list's pull requests by number, as last read (Azure DevOps's detail diffs one's head and
    /// base before its own read answers). Raises no <see cref="Changed"/>.</summary>
    public IReadOnlyDictionary<int, HostedPullRequest> OpenPulls
    {
        get
        {
            lock (_lock)
                return _openPulls;
        }
    }

    /// <summary>A pull request or issue action that failed after its detail gave way to another one (or closed): above
    /// the PRs tab's lists, until dismissed or replaced; cleared with the lists.</summary>
    public string? ActionNotice
    {
        get
        {
            lock (_lock)
                return _actionNotice;
        }

        set
        {
            lock (_lock)
            {
                if (_actionNotice == value)
                    return;
                _actionNotice = value;
                _dirty = true;
            }

            RaiseIfChanged();
        }
    }

    /// <summary>The client, the repository and its remote while connected: the PR detail loads and acts through
    /// them.</summary>
    public (IHostingProvider Client, HostedRepository Repository, string Remote)? Api
    {
        get
        {
            lock (_lock)
            {
                return _connection is HostingConnection.Connected && _client is { } client && _identity is { } identity
                    ? (client, identity.Repository, identity.Remote)
                    : null;
            }
        }
    }

    /// <summary>The connected provider's kind, whose words the PRs tab and the detail use; GitHub while none is
    /// connected.</summary>
    public HostingKind Kind => Api?.Client.Kind ?? HostingKind.GitHub;

    /// <summary>Whether the connected provider offers <paramref name="capability"/>; true while none is connected (an
    /// action then says the tab is not connected).</summary>
    public bool Offers(HostingCapabilities capability) =>
        Api is not { } api || (api.Client.Capabilities & capability) == capability;

    /// <summary>The web page of <paramref name="target"/> in the connected repository; null while not
    /// connected.</summary>
    public Uri? WebUrl(HostedWebTarget target) => Api is { } api ? api.Client.WebURL(target, api.Repository) : null;

    /// <summary>Whether <paramref name="list"/> has been read (rows or an error).</summary>
    public bool IsRead(HostingList list) =>
        Lists.TryGetValue(list, out var state) && (state.Rows is not null || state.Error is not null);

    /// <summary>The row of <paramref name="item"/> in any list.</summary>
    public HostedRow? Row(HostedItem item)
    {
        var lists = Lists;
        foreach (var list in HostingLists.All)
        {
            if (lists.TryGetValue(list, out var state) && state.Rows?.FirstOrDefault(row => row.Item == item) is { } row)
                return row;
        }

        return null;
    }

    /// <summary>The item numbered <paramref name="number"/>: a pull request unless only the Issues list has
    /// it.</summary>
    public HostedItem Item(int number) =>
        Row(new HostedItem.PullRequest(number))?.Item ?? Row(new HostedItem.Issue(number))?.Item
        ?? new HostedItem.PullRequest(number);

    // Driving

    /// <summary>
    /// Runs while the repo tab shows: resolves the connection, loads the lists when they were never read or are stale,
    /// then, while the PRs tab shows, every <see cref="RefreshInterval"/> until <paramref name="cancellationToken"/> is
    /// cancelled (then it returns, without throwing). Returns at once when not connected; returns after the first load
    /// while the window is not visible (a background launch still gets its lists), the repo tab is a kept-alive one
    /// that is not shown, or the PRs tab is not shown (the chips need one read, not polling).
    /// </summary>
    public async Task WatchAsync(Source source, Profile? profile, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        await ResolveAsync(source, profile, cancellationToken).ConfigureAwait(false);
        bool load;
        lock (_lock)
        {
            if (_connection is not HostingConnection.Connected || cancellationToken.IsCancellationRequested)
                return;
            // A list the host refused the token for loads again at once: the account may just have been reconnected.
            load = _lastRefresh is null
                || (source.WindowVisible && source.IsShown && (IsStaleLocked() || IsRefusedLocked()));
        }

        if (load)
            await RefreshAsync(cancellationToken).ConfigureAwait(false);
        if (!source.WindowVisible || !source.IsShown || !source.ListsShown)
            return;
        while (true)
        {
            try
            {
                await _sleep(RefreshInterval, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (cancellationToken.IsCancellationRequested)
                return;
            await RefreshAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The app became active while the repo tab shows: reloads stale lists (and so the graph's chips). The
    /// task never faults.</summary>
    public Task RefreshIfStale()
    {
        lock (_lock)
        {
            if (_connection is not HostingConnection.Connected || !IsStaleLocked())
                return Task.CompletedTask;
        }

        return StartRefresh();
    }

    /// <summary>Reloads the lists now (after an action changed a pull request, or a fetch), unless a rate limit
    /// holds. The task never faults.</summary>
    public Task RefreshNow()
    {
        lock (_lock)
        {
            if (_connection is not HostingConnection.Connected)
                return Task.CompletedTask;
        }

        return StartRefresh();
    }

    /// <summary>The tab closed: the refresh started outside <see cref="WatchAsync"/> is cancelled, and every answer
    /// still in flight is dropped. (The watch itself ends with its cancellation token.)</summary>
    public void Stop()
    {
        CancellationTokenSource? cancel;
        lock (_lock)
        {
            cancel = _refreshCancel;
            _refreshCancel = null;
            _refreshGeneration++;
            _resolveGeneration++;
        }

        cancel?.Cancel();
    }

    private Task StartRefresh()
    {
        var cancel = new CancellationTokenSource();
        CancellationTokenSource? previous;
        lock (_lock)
        {
            previous = _refreshCancel;
            _refreshCancel = cancel;
        }

        previous?.Cancel();
        return Task.Run(() => RefreshAsync(cancel.Token));
    }

    private bool IsStaleLocked() => _lastRefresh is not { } last || _now() - last > StaleAfter;

    private bool IsRefusedLocked() => _lists.Values.Any(state => state.Error?.Reconnect == true);

    private void RaiseIfChanged()
    {
        bool raise;
        lock (_lock)
        {
            raise = _dirty;
            _dirty = false;
        }

        if (raise)
            Changed?.Invoke();
    }

    // Resolving

    private async Task ResolveAsync(Source source, Profile? profile, CancellationToken cancellationToken)
    {
        int generation;
        bool needsClient;
        Identity? identity;
        Source? key;
        lock (_lock)
        {
            generation = ++_resolveGeneration;
            needsClient = TryResolveLocked(source, profile, out identity, out key);
        }

        RaiseIfChanged();
        if (!needsClient || identity is not { Account: { } account, ProfileId: { } profileId })
            return;

        // The account was picked by the remote's own host (RepositoryFor): only its client, built for that host, ever
        // gets its token. Any failure to read the token or build the client (none stored, a sign-in to renew, a bent
        // host, a kind whose client is not ported yet) is the Connect card with the account.
        IHostingProvider? client;
        try
        {
            client = await HostingProviders.ForAsync(
                account, profileId, TokenProvider(_accessToken, account, profileId), _http, cancellationToken)
                .ConfigureAwait(false);
            // Data Center offers drafts only once CurrentUserAsync read its version, and Capabilities raises no
            // change: read it before the tab connects, so Create PR's Draft switch is right from the start. A failed
            // read still connects (without Draft); a cancel ends here with no connection, as a cancelled ForAsync.
            if (client is BitbucketDCClient dataCenter)
            {
                try
                {
                    _ = await dataCenter.CurrentUserAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (HostingError)
                {
                }
            }
        }
        catch (Exception)
        {
            client = null;
        }

        lock (_lock)
        {
            if (generation != _resolveGeneration || cancellationToken.IsCancellationRequested)
                return;
            if (client is null)
            {
                DisconnectLocked(new HostingConnection.NotConnected(account));
            }
            else
            {
                _client = client;
                _clientSource = key;
                ConnectLocked(identity);
            }
        }

        RaiseIfChanged();
    }

    /// <summary>Resolves what needs no token; true (with the identity and the client's source key) when the token must
    /// be read for a new client.</summary>
    private bool TryResolveLocked(Source source, Profile? profile, out Identity? identity, out Source? key)
    {
        identity = null;
        key = null;
        if (source.Stub is { } stub)
        {
            // The stub's fixtures name no hosted repository; a stub checkout fetches from the stub's remote.
            _client = stub.Client;
            ConnectLocked(new Identity(null, null, stub.Repository, stub.Remote));
            return false;
        }

        if (!source.ProfilesLoaded)
        {
            SetConnectionLocked(new HostingConnection.Resolving());
            return false;
        }

        if (profile is null || profile.Accounts.Count == 0)
        {
            DisconnectLocked(new HostingConnection.NotConnected(null));
            return false;
        }

        if (!source.RemotesKnown)
        {
            SetConnectionLocked(new HostingConnection.Resolving());
            return false;
        }

        if (Remote(source.Remotes, profile) is not { } found)
        {
            DisconnectLocked(new HostingConnection.NoRemote(profile.Accounts[0].Host));
            return false;
        }

        var resolved = new Identity(profile.Id, found.Account, found.Repository, found.Name);
        // Settings closing (SettingsOpen) still reads the token again: a reconnect changes nothing else. So does a
        // list the host refused the token for.
        var resolvedKey = source.WithoutPolling;
        if (_client is not null && resolved == _identity && resolvedKey == _clientSource && !IsRefusedLocked())
        {
            ConnectLocked(resolved);
            return false;
        }

        if (resolved != _identity)
        {
            // The cards show skeletons, never the last account's or repository's rows, while the token is read.
            _identity = null;
            ForgetListsLocked();
            SetConnectionLocked(new HostingConnection.Resolving());
        }

        identity = resolved;
        key = resolvedKey;
        return true;
    }

    private void ConnectLocked(Identity identity)
    {
        if (identity != _identity)
            ForgetListsLocked();
        _identity = identity;
        SetConnectionLocked(new HostingConnection.Connected(identity.Repository));
    }

    private void DisconnectLocked(HostingConnection connection)
    {
        _client = null;
        _clientSource = null;
        _identity = null;
        ForgetListsLocked();
        SetConnectionLocked(connection);
    }

    private void SetConnectionLocked(HostingConnection connection)
    {
        if (_connection == connection)
            return;
        _connection = connection;
        _dirty = true;
    }

    /// <summary>Another account or repository: nothing of the old one may show, and its answers still in flight are
    /// dropped.</summary>
    private void ForgetListsLocked()
    {
        _refreshGeneration++;
        if (_lists.Count > 0 || _checks.Count > 0 || _branchPullRequests.Count > 0 || _actionNotice is not null)
            _dirty = true;
        _lists = new Dictionary<HostingList, HostingListState>();
        _checks = new Dictionary<string, ChecksState>();
        _branchPullRequests = new Dictionary<string, PullRequestChip>();
        _openPulls = new Dictionary<int, HostedPullRequest>();
        _settledChecks.Clear();
        _lastRefresh = null;
        _pausedUntil = null;
        _actionNotice = null;
    }

    /// <summary>
    /// <c>origin</c> when it names a repository on the host of one of <paramref name="profile"/>'s accounts, else the
    /// first remote that does, with that repository and account. The account on the remote's own host
    /// (<see cref="HostingProviders.RepositoryFor"/>) reads its URL; no other account is tried, so its token never goes
    /// to another host.
    /// </summary>
    public static (string Name, HostedRepository Repository, HostingAccount Account)? Remote(
        IReadOnlyList<HostingRemote> remotes, Profile profile)
    {
        ArgumentNullException.ThrowIfNull(remotes);
        ArgumentNullException.ThrowIfNull(profile);
        var ordered = remotes.Where(remote => remote.Name == "origin").Concat(remotes.Where(remote => remote.Name != "origin"));
        foreach (var remote in ordered)
        {
            if (HostingProviders.RepositoryFor(remote.Url, profile) is { } found)
                return (remote.Name, found.Repository, found.Account);
        }

        return null;
    }

    /// <summary>
    /// The token provider of <paramref name="account"/>'s client, through <paramref name="accessToken"/>: a missing
    /// token (null) and a sign-in that cannot be renewed (<see cref="RefresherErrorKind.ReconnectNeeded"/>) are
    /// <see cref="HostingError"/> Unauthorized, so every list and the detail offer Reconnect; a renewal that failed
    /// without a rejection throws its own failure; anything else comes out as it is.
    /// </summary>
    public static HostingTokenProvider TokenProvider(HostingAccessToken accessToken, HostingAccount account, Guid profileId)
    {
        ArgumentNullException.ThrowIfNull(accessToken);
        ArgumentNullException.ThrowIfNull(account);
        return async (rejected, cancellationToken) =>
        {
            string? token;
            try
            {
                token = await accessToken(account, profileId, rejected, cancellationToken).ConfigureAwait(false);
            }
            catch (RefresherError error) when (error.Kind == RefresherErrorKind.ReconnectNeeded)
            {
                throw HostingError.Unauthorized();
            }
            catch (RefresherError error) when (error.Kind == RefresherErrorKind.RefreshFailed && error.InnerException is not null)
            {
                throw error.InnerException;
            }

            return token ?? throw HostingError.Unauthorized();
        };
    }

    // Loading

    /// <summary>Reloads the lists the sidebar shows (rows already shown stay until the new ones are in), then the
    /// checks of their pull requests. Skipped while a rate limit holds. Never throws.</summary>
    private async Task RefreshAsync(CancellationToken cancellationToken)
    {
        IHostingProvider client;
        HostedRepository repository;
        string remote;
        int generation;
        lock (_lock)
        {
            if (_connection is not HostingConnection.Connected connected || _client is null || _identity is null)
                return;
            if (_pausedUntil is { } paused && paused > _now())
                return;
            client = _client;
            repository = connected.Repository;
            remote = _identity.Remote;
            generation = ++_refreshGeneration;
        }

        var shown = new HashSet<HostingList>(_shownLists());
        // A provider without issues reads no Issues list (the PRs tab leaves its card out too).
        if ((client.Capabilities & HostingCapabilities.Issues) == 0)
            shown.Remove(HostingList.Assigned);
        var (results, heads, open) = await FetchListsAsync(client, repository, remote, shown, cancellationToken)
            .ConfigureAwait(false);
        List<string> commits;
        lock (_lock)
        {
            if (generation != _refreshGeneration || cancellationToken.IsCancellationRequested)
                return;
            // A failed All open keeps the chips and pull requests it last gave.
            if (heads is not null && !SameEntries(heads, _branchPullRequests))
            {
                _branchPullRequests = heads;
                _dirty = true;
            }

            if (open is not null)
                _openPulls = open;
            var lists = new Dictionary<HostingList, HostingListState>(_lists);
            // A hidden list keeps no rows or error: shown again, it starts on its skeleton and loads.
            foreach (var list in HostingLists.All.Where(list => list != HostingList.AllOpen && !shown.Contains(list)))
                lists.Remove(list);
            foreach (var (list, result) in results)
            {
                lists[list] = result.Error is { } error
                    ? (lists.GetValueOrDefault(list) ?? new HostingListState()) with { Error = ListErrorLocked(error) }
                    : new HostingListState(result.Value);
            }

            if (!SameEntries(lists, _lists))
            {
                _lists = lists;
                _dirty = true;
            }

            commits = CheckedCommitsLocked();
        }

        RaiseIfChanged();
        await RefreshChecksAsync(client, repository, commits, generation, cancellationToken).ConfigureAwait(false);
        // Only a refresh that ran to its end counts: one cut short (the PRs tab showing restarts the watch) runs again.
        lock (_lock)
        {
            if (generation == _refreshGeneration && !cancellationToken.IsCancellationRequested)
                _lastRefresh = _now();
        }
    }

    /// <summary>The head commits whose checks to read: My PRs, Review requested, then All open, each once, none whose
    /// checks all passed, at most <see cref="MaxCheckedCommits"/>.</summary>
    private List<string> CheckedCommitsLocked()
    {
        var commits = new List<string>();
        var rows = new[] { HostingList.Mine, HostingList.ReviewRequested, HostingList.AllOpen }
            .SelectMany(list => _lists.GetValueOrDefault(list)?.Rows ?? []);
        foreach (var sha in rows.Select(row => row.HeadSHA).OfType<string>())
        {
            if (commits.Contains(sha) || _settledChecks.Contains(sha))
                continue;
            commits.Add(sha);
            if (commits.Count == MaxCheckedCommits)
                break;
        }

        return commits;
    }

    private async Task RefreshChecksAsync(
        IHostingProvider client, HostedRepository repository, List<string> commits, int generation,
        CancellationToken cancellationToken)
    {
        if (commits.Count == 0)
            return;
        var results = await Task.WhenAll(commits.Select(sha => CaptureAsync(async () => ChecksStates.From(
                await client.CheckRunsAsync(sha, repository, cancellationToken).ConfigureAwait(false)))))
            .ConfigureAwait(false);
        lock (_lock)
        {
            if (generation != _refreshGeneration || cancellationToken.IsCancellationRequested)
                return;
            var checks = new Dictionary<string, ChecksState>(_checks);
            for (var index = 0; index < commits.Count; index++)
            {
                var result = results[index];
                if (result.Error is { } error)
                {
                    // A token without the checks permission reads lists but not check runs: the rows show no state. A
                    // rate limit still pauses the refreshes (ListErrorLocked).
                    _ = ListErrorLocked(error);
                    Trace.WriteLine($"Histq: check runs unreadable: {(error as HostingError)?.Kind.ToString() ?? error.GetType().Name}");
                }
                else if (result.Value is { } state)
                {
                    checks[commits[index]] = state;
                    if (state == ChecksState.Success)
                        _settledChecks.Add(commits[index]);
                }
                else
                {
                    checks.Remove(commits[index]);
                }
            }

            if (!SameEntries(checks, _checks))
            {
                _checks = checks;
                _dirty = true;
            }
        }

        RaiseIfChanged();
    }

    /// <summary>The card's text for a failed read, in the words of this tab's host; a rate limit also pauses the
    /// refreshes until it ends.</summary>
    private HostingListError ListErrorLocked(Exception error)
    {
        var kind = _client?.Kind ?? HostingKind.GitHub;
        string HostText(HostingError hostingError) =>
            hostingError.Description(KindName(kind), kind.PullRequestNoun.ToLowerInvariant());
        if (error is not HostingError hosting)
            return new HostingListError(DisplayText.RedactSecrets(error.Message), false);
        switch (hosting.Kind)
        {
            case HostingErrorKind.Unauthorized:
                var host = _identity?.Account is { } account ? ProviderName(account) : "GitHub";
                return new HostingListError($"{host} refused the token (revoked or expired).", true);
            case HostingErrorKind.RateLimited:
                _pausedUntil = hosting.ResetsAt ?? _now().AddSeconds(60);
                return new HostingListError($"{HostText(hosting)} Histq tries again then.", false);
            case HostingErrorKind.SecondaryRateLimited:
                _pausedUntil = _now().AddSeconds(hosting.RetryAfterSeconds ?? 60);
                return new HostingListError(HostText(hosting), false);
            default:
                return new HostingListError(HostText(hosting), false);
        }
    }

    /// <summary>The host's product name (the Mac's App-side <c>HostingKind.name</c>).</summary>
    public static string KindName(HostingKind kind) => kind switch
    {
        HostingKind.GitHub => "GitHub",
        HostingKind.GitLab => "GitLab",
        HostingKind.BitbucketCloud => "Bitbucket",
        HostingKind.BitbucketDataCenter => "Bitbucket Data Center",
        _ => "Azure DevOps",
    };

    /// <summary>The product name shown for an account (the Mac's App-side <c>HostingAccount.providerName</c>): GitHub
    /// Enterprise Server and GitLab Self-Managed off github.com and gitlab.com.</summary>
    public static string ProviderName(HostingAccount account) => account.Kind switch
    {
        HostingKind.GitHub => IsHost(account, "github.com") ? "GitHub" : "GitHub Enterprise Server",
        HostingKind.GitLab => IsHost(account, "gitlab.com") ? "GitLab" : "GitLab Self-Managed",
        _ => KindName(account.Kind),
    };

    private static bool IsHost(HostingAccount account, string host) =>
        string.Equals(account.Host.ToLowerInvariant(), host, StringComparison.Ordinal);

    /// <summary>
    /// The <paramref name="shown"/> lists at once. My PRs and Review requested come from the search API (issue-shaped
    /// hits); the hits that All open has take its head commit (for the checks) and draft flag. All open is read even
    /// when hidden: the chips by remote branch (null when it failed), its pull requests by number (null when it failed)
    /// and the other lists need it.
    /// </summary>
    private static async Task<(
        List<(HostingList List, Outcome<IReadOnlyList<HostedRow>> Result)> Lists,
        IReadOnlyDictionary<string, PullRequestChip>? Heads,
        IReadOnlyDictionary<int, HostedPullRequest>? Open)> FetchListsAsync(
        IHostingProvider client, HostedRepository repository, string remote, IReadOnlySet<HostingList> shown,
        CancellationToken cancellationToken)
    {
        var openRead = CaptureAsync(() => client.PullRequestsAsync(repository, HostedListState.Open, cancellationToken));
        var mineRead = shown.Contains(HostingList.Mine)
            ? CaptureAsync(() => client.MyOpenPullRequestsAsync(repository, cancellationToken))
            : null;
        var reviewRead = shown.Contains(HostingList.ReviewRequested)
            ? CaptureAsync(() => client.ReviewRequestedPullRequestsAsync(repository, cancellationToken))
            : null;
        var assignedRead = shown.Contains(HostingList.Assigned)
            ? CaptureAsync(() => client.AssignedOpenIssuesAsync(repository, cancellationToken))
            : null;
        var pulls = await openRead.ConfigureAwait(false);
        var mine = mineRead is null ? (Outcome<IReadOnlyList<HostedIssue>>?)null : await mineRead.ConfigureAwait(false);
        var review = reviewRead is null ? (Outcome<IReadOnlyList<HostedIssue>>?)null : await reviewRead.ConfigureAwait(false);
        var assigned = assignedRead is null
            ? (Outcome<IReadOnlyList<HostedIssue>>?)null
            : await assignedRead.ConfigureAwait(false);

        var byNumber = new Dictionary<int, HostedPullRequest>();
        foreach (var pull in pulls.Value ?? [])
            byNumber.TryAdd(pull.Number, pull);
        var lists = new List<(HostingList, Outcome<IReadOnlyList<HostedRow>>)>
        {
            (HostingList.AllOpen, Map(pulls, all => all.Select(HostedRow.FromPull))),
        };
        if (mine is { } mineHits)
            lists.Add((HostingList.Mine, Map(mineHits, hits => hits.Select(hit => HostedRow.FromSearchHit(hit, byNumber.GetValueOrDefault(hit.Number))))));
        if (review is { } reviewHits)
            lists.Add((HostingList.ReviewRequested, Map(reviewHits, hits => hits.Select(hit => HostedRow.FromSearchHit(hit, byNumber.GetValueOrDefault(hit.Number))))));
        if (assigned is { } issueHits)
            lists.Add((HostingList.Assigned, Map(issueHits, hits => hits.Where(hit => !hit.IsPullRequest).Select(hit => HostedRow.FromSearchHit(hit, null)))));
        if (pulls.Error is not null)
            return (lists, null, null);
        return (lists, BranchPullRequestsOf(pulls.Value!, repository, remote, client.Kind.NumberPrefix), byNumber);
    }

    private static Outcome<IReadOnlyList<HostedRow>> Map<T>(
        Outcome<IReadOnlyList<T>> outcome, Func<IReadOnlyList<T>, IEnumerable<HostedRow>> rows) =>
        outcome.Error is { } error ? new(null, error) : new([.. rows(outcome.Value!)], null);

    /// <summary>
    /// The chips of <paramref name="pulls"/> by remote branch: only open pull requests whose head's <c>owner:branch</c>
    /// label names the repository's owner (a fork's head is another repository's branch). When two pull requests share
    /// a head, the lowest number wins. <paramref name="numberPrefix"/> goes before each chip's number (<c>!</c> on
    /// GitLab).
    /// </summary>
    public static IReadOnlyDictionary<string, PullRequestChip> BranchPullRequestsOf(
        IReadOnlyList<HostedPullRequest> pulls, HostedRepository repository, string remote, string numberPrefix)
    {
        ArgumentNullException.ThrowIfNull(pulls);
        ArgumentNullException.ThrowIfNull(repository);
        var result = new Dictionary<string, PullRequestChip>(StringComparer.Ordinal);
        foreach (var pull in pulls.Where(pull => pull.State == "open").OrderBy(pull => pull.Number))
        {
            var colon = pull.Head.Label?.IndexOf(':', StringComparison.Ordinal) ?? -1;
            if (colon < 0 || !string.Equals(
                    pull.Head.Label![..colon].ToLowerInvariant(), repository.Owner.ToLowerInvariant(),
                    StringComparison.Ordinal))
            {
                continue;
            }

            result.TryAdd(
                $"{remote}/{pull.Head.Ref}",
                new PullRequestChip(pull.Number, pull.Draft ?? false, $"{remote}/{pull.Base.Ref}", numberPrefix));
        }

        return result;
    }

    private static async Task<Outcome<T>> CaptureAsync<T>(Func<Task<T>> body)
    {
        try
        {
            return new(await body().ConfigureAwait(false), null);
        }
        catch (Exception error)
        {
            return new(default, error);
        }
    }

    private static bool SameEntries<TKey, TValue>(IReadOnlyDictionary<TKey, TValue> a, IReadOnlyDictionary<TKey, TValue> b)
        where TKey : notnull =>
        a.Count == b.Count
        && a.All(pair => b.TryGetValue(pair.Key, out var value) && EqualityComparer<TValue>.Default.Equals(pair.Value, value));
}
