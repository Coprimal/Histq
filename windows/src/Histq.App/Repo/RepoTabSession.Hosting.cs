// The tab's code host side (the sidebar's PRs tab and the graph's PR chips): the tab's own HostingStore (`let github =
// HostingStore()`, 1315), driven as the Mac's GitHubDriver drives it (App/GitHub/PRListSection.swift 15-62 at 76522de:
// `.task(id: source)` restarts `watch` when the profile, the remotes, the shown tab or the sidebar tab change), read
// again after a fetch only while the tab shows (1839, 6607), and stopped with the tab (`github.stop()`, 1605).
// Differences from the Mac:
// - The session drives the store itself (no SwiftUI view): the watch restarts on the UI thread whenever its Source
//   changes (a profile swap, a read of the remotes, the tab shown or hidden, the PRs tab shown or hidden), each watch
//   only after the one before it ended, so a late resolve of an old watch never drops the new one's client.
// - The window's visibility and Settings being open reach no session yet: WindowVisible follows the tab shown, and
//   SettingsOpen is always false. Every sign-in and Disconnect in Settings › Integrations changes the profile's
//   accounts (a sign-in needs the host free), so the profile swap restarts the watch and the token is read again.
// - The app becoming active (the Mac's `refreshIfStale` on didBecomeActive) is the tab shown again here: its restart
//   reloads stale lists (RefreshIfStale only when the show restarted nothing).
// - The sidebar lists shown are read from the prefs at each refresh, off the UI thread; a list shown again does not
//   load at once yet (the Mac's `onChange(of: pullRequestLists)`): it comes with the PRs tab (phase 8). SetPrsTabShown
//   is called by the sidebar (SidebarView.ShowTab, and AttachSession when the PRs tab already shows).
// - The store's Changed comes on a thread-pool thread: HostingChanged is raised on the UI thread, at most one queued.
// - QA builds with `-HistqGitHubStub YES` give the Source the GitHub stub's client and repository (the Mac's
//   `isStub`, GitHubDriver), so no profile or token is read.
// - The pull request or issue panel 2 shows (`openHosted` 1269-1275, `selectHosted` 4004-4016, `pullDetail` 1317):
//   SelectHosted closes the open file and tool, records the item and starts the pull request's load in the click's
//   call (Load only reads the store and sets the page's state there; its requests run off the UI thread), then raises
//   HostedChanged, so the layout shows the detail's placeholder in that frame. The Mac closes it inside closeFile and
//   selectFile; here the layout calls CloseHosted where a file or tool opens and on a graph, ref or compare selection
//   (Diff.cs and Tools.cs know nothing of it). The page's Changed comes on any thread: PullDetailChanged is raised on
//   the UI thread, at most one queued. Its actions show in the footer's running status (beginOperation, 1410:
//   BeginRunning, ended on the UI thread); Azure's local diff and the Activity sort setting are left to its defaults
//   (no seam for them yet). An issue has no page model yet (IssueDetailModel, phase 10): nothing loads.
// Ported from RepoSession.swift at 76522de.
using System.Diagnostics;
using Histq.App.Settings;
using Histq.App.Shell;
using Histq.App.Sidebar;
using Histq.App.Support;
using Histq.Core;
using Microsoft.UI.Dispatching;

namespace Histq.App.Repo;

internal sealed partial class RepoTabSession
{
    // UI thread: the store (made on first use), the source of the running watch, that watch (each one awaits the one
    // before it) and its cancellation, and the PRs tab shown.
    private HostingStore? _hosting;
    private HostingStore.Source? _hostingSource;
    private Task _hostingWatch = Task.CompletedTask;
    private CancellationTokenSource? _hostingCancel;
    private bool _prsTabShown;

    /// <summary>1 while a <see cref="HostingChanged"/> is queued on the UI thread (any thread, Interlocked).</summary>
    private int _hostingChangeQueued;

    // UI thread: the open pull request's page model and its view of the store, made on first use.
    private PullRequestPage? _pullDetail;
    private HostingStorePageHost? _pageHost;

    /// <summary>1 while a <see cref="PullDetailChanged"/> is queued on the UI thread (any thread,
    /// Interlocked).</summary>
    private int _pullChangeQueued;

    /// <summary>The tab's code host repository, its lists and the graph's PR chips (the Mac's
    /// <c>RepoSession.github</c>): its account is the tab profile's for the remote's host, its token read through
    /// <see cref="HostingTokens.AccessTokenAsync"/> off the UI thread. Read its properties on the UI thread after
    /// <see cref="HostingChanged"/>. UI thread.</summary>
    internal HostingStore Hosting
    {
        get
        {
            if (_hosting is null)
            {
                _hosting = new HostingStore(HostingAccessTokenAsync, shownLists: ShownHostingLists);
                _hosting.Changed += OnHostingChanged;
            }

            return _hosting;
        }
    }

    /// <summary><see cref="Hosting"/>'s connection, lists, checks, chips or notice changed. UI thread.</summary>
    internal event Action? HostingChanged;

    /// <summary>The sidebar shows the PRs tab (true) or another one: only while it shows do the lists refresh every
    /// <see cref="HostingStore.RefreshInterval"/>. UI thread.</summary>
    internal void SetPrsTabShown(bool shown)
    {
        if (_prsTabShown == shown)
            return;
        _prsTabShown = shown;
        UpdateHosting();
    }

    /// <summary>The pull request or issue panel 2 shows instead of the graph (the Mac's <c>openHosted</c>); null shows
    /// the graph, the open file or the open tool. Never set with <see cref="OpenFile"/> or <see cref="OpenTool"/>. UI
    /// thread.</summary>
    internal HostedItem? OpenHosted { get; private set; }

    /// <summary>A pull request or issue was opened (<see cref="SelectHosted"/>) or closed (null), in that call. UI
    /// thread.</summary>
    internal event Action<HostedItem?>? HostedChanged;

    /// <summary>The open pull request's page model (the Mac's <c>pullDetail</c>), one per tab, its last 8 details kept
    /// for a revisit. Read its properties on the UI thread after <see cref="PullDetailChanged"/>. UI thread.</summary>
    internal PullRequestPage PullDetail
    {
        get
        {
            if (_pullDetail is null)
            {
                _pullDetail = new PullRequestPage(beginOperation: BeginPageOperation);
                _pullDetail.Changed += OnPullDetailChanged;
            }

            return _pullDetail;
        }
    }

#if HISTQ_QA
    /// <summary>QA (<c>-HistqPrRun</c>): the load the last pull request click started (<see cref="SelectHosted"/>),
    /// whose <see cref="PrLoadRun.Completed"/> is the page settled; null before the first. UI thread.</summary>
    internal PrLoadRun? QaLastPullRun { get; private set; }

#endif
    /// <summary>The page model's view of <see cref="Hosting"/> (client, repository, list rows, refresh, notice), for
    /// its loads and actions. UI thread.</summary>
    internal IPrPageHost PageHost => _pageHost ??= new HostingStorePageHost(Hosting);

    /// <summary><see cref="PullDetail"/>'s state changed (a load's answer, an action). UI thread, at most one
    /// queued.</summary>
    internal event Action? PullDetailChanged;

    /// <summary>
    /// Shows <paramref name="item"/> in panel 2 now (a click on its row in the PRs tab; RepoSession.selectHosted): the
    /// open file and tool close, a pull request's load starts (<see cref="PullDetail"/> is Loading, or shows its kept
    /// detail, when this returns; its absolute dates in <paramref name="dateFormat"/>, the dateFormat preference, null
    /// or empty for its default) and <see cref="HostedChanged"/> is raised before this returns, so the placeholder
    /// shows in the click's frame. The same item again loads it again. Leaving the editor's unsaved text, or the conflict
    /// editor's unsaved ticks, asks first: the open then waits for Save or Don't Save and is dropped by Cancel. UI
    /// thread.
    /// </summary>
    internal void SelectHosted(HostedItem item, string? dateFormat)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (_disposed)
            return;
        FlushConflictEdits?.Invoke();
        if (LeaveAsks)
        {
            LeaveThen(() => SelectHosted(item, dateFormat));
            return;
        }

        NoteSelection();
        if (OpenFile is not null)
            SelectFile(null);
        CloseTool();
        OpenHosted = item;
        if (item is HostedItem.PullRequest pull)
        {
            PullRequestPage page = PullDetail;
            page.DateFormat = string.IsNullOrWhiteSpace(dateFormat) ? null : dateFormat;
#if HISTQ_QA
            QaLastPullRun = page.Load(pull.Number, PageHost);
#else
            _ = page.Load(pull.Number, PageHost);
#endif
        }
        else
        {
            _pullDetail?.Close();
        }

        HostedChanged?.Invoke(item);
    }

    /// <summary>Closes the open pull request or issue (another selection, a file or tool opened, Esc): a load still on
    /// its way is dropped and <see cref="HostedChanged"/> is raised with null in this call. UI thread.</summary>
    internal void CloseHosted()
    {
        if (OpenHosted is null)
            return;
        OpenHosted = null;
        _pullDetail?.Close();
        HostedChanged?.Invoke(null);
    }

    /// <summary>The tab was shown or hidden (<see cref="SetShown"/>): the watch restarts with it, and the restart reloads
    /// stale lists as the tab shows. UI thread.</summary>
    private void HostingShownChanged(bool shown)
    {
        if (!UpdateHosting() && shown && !_disposed)
            _ = Hosting.RefreshIfStale();
    }

    /// <summary>The profile was swapped (any thread): the store takes it on the UI thread.</summary>
    private void QueueHostingUpdate()
    {
        DispatcherQueue? dispatcher;
        lock (_gate)
            dispatcher = _dispatcher;
        dispatcher?.TryEnqueue(() => UpdateHosting());
    }

    /// <summary>
    /// Restarts the watch when its source changed: the profile the writes use now (read once, its id and accounts),
    /// the remotes as last read with their fetch URLs, the tab shown and the PRs tab shown. The new watch starts once
    /// the cancelled one ended, off the UI thread. True when it restarted. UI thread.
    /// </summary>
    private bool UpdateHosting()
    {
        if (_disposed)
            return false;
        Profile? profile;
        bool loaded, shown;
        lock (_gate)
        {
            profile = _profile;
            loaded = _profileApplied > 0;
            shown = !_hidden;
        }

        List<HostingRemote> remotes = [];
        foreach (string name in _remoteNames ?? [])
        {
            if (_remoteUrls.GetValueOrDefault(name) is { } url)
                remotes.Add(new HostingRemote(name, url));
        }

        HostingStore.StubHost? stub = null;
#if HISTQ_QA
        stub = GitHubStub.StubHost;
#endif
        var source = new HostingStore.Source(
            loaded, profile?.Id, profile?.Accounts ?? [], remotes, RemotesKnown: _remoteNames is not null,
            SettingsOpen: false, WindowVisible: shown, ListsShown: _prsTabShown, IsShown: shown, Stub: stub);
        if (source == _hostingSource)
            return false;
        _hostingSource = source;
        _hostingCancel?.Cancel();
        var cancel = new CancellationTokenSource();
        _hostingCancel = cancel;
        CancellationToken ct = cancel.Token;
        HostingStore store = Hosting;
        Task previous = _hostingWatch;
        _hostingWatch = Task.Run(async () =>
        {
            await previous.ConfigureAwait(false);
            if (ct.IsCancellationRequested)
                return;
            try
            {
                await store.WatchAsync(source, profile, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception error)
            {
                // Its kind only: a host's answer may quote the request.
                Trace.WriteLine($"Histq: the code host's lists not watched: {error.GetType().Name}");
            }
        }, CancellationToken.None);
        return true;
    }

    /// <summary>A fetch or pull went through: the lists are read again (a pull request opened meanwhile gets its
    /// chip), only in the shown tab; a hidden one reloads its stale lists as it shows again. UI thread.</summary>
    private void RefreshHostingAfterFetch()
    {
        bool shown;
        lock (_gate)
            shown = !_hidden;
        if (shown && !_disposed && _hosting is { } store)
            _ = store.RefreshNow();
    }

    /// <summary>The tab closed: the watch is cancelled (the store's Stop does not end it) and the store stops, its
    /// answers in flight dropped. UI thread.</summary>
    private void StopHosting()
    {
        _hostingCancel?.Cancel();
        _hostingCancel = null;
        OpenHosted = null;
        if (_pullDetail is { } page)
        {
            page.Changed -= OnPullDetailChanged;
            page.Close();
        }

        if (_hosting is not { } store)
            return;
        store.Changed -= OnHostingChanged;
        store.Stop();
    }

    /// <summary>The page model's footer operation (RepoSession.beginOperation, set on pullDetail at 1410): an action's
    /// title shows in <see cref="RunningTitle"/> from its start (on the UI thread; a start on another thread is queued
    /// there) until the returned action runs (any thread, once; the end is queued to the UI thread after the start).
    /// </summary>
    private Action BeginPageOperation(string title)
    {
        DispatcherQueue? dispatcher;
        lock (_gate)
            dispatcher = _dispatcher;
        if (dispatcher is null)
            return static () => { };
        // UI thread only: the operation shown, until its end.
        RunningOperation? running = null;

        void Begin()
        {
            if (!_disposed)
                running = BeginRunning(title);
        }

        void End()
        {
            if (running is not { } operation)
                return;
            running = null;
            EndRunning(operation);
        }

        if (dispatcher.HasThreadAccess)
            Begin();
        else
            dispatcher.TryEnqueue(Begin);
        int ended = 0;
        return () =>
        {
            if (Interlocked.Exchange(ref ended, 1) == 1)
                return;
            if (dispatcher.HasThreadAccess)
                End();
            else
                dispatcher.TryEnqueue(End);
        };
    }

    /// <summary>The page model changed (any thread, also inside Load and Close on the UI thread):
    /// <see cref="PullDetailChanged"/> is queued on the UI thread, once until it ran.</summary>
    private void OnPullDetailChanged()
    {
        if (Interlocked.Exchange(ref _pullChangeQueued, 1) == 1)
            return;
        DispatcherQueue? dispatcher;
        lock (_gate)
            dispatcher = _dispatcher;
        if (dispatcher is null || !dispatcher.TryEnqueue(RaisePullDetailChanged))
            Volatile.Write(ref _pullChangeQueued, 0);
    }

    private void RaisePullDetailChanged()
    {
        Volatile.Write(ref _pullChangeQueued, 0);
        if (_disposed)
            return;
        try
        {
            PullDetailChanged?.Invoke();
        }
        catch (Exception error)
        {
            CrashLog.Recovered("RepoTabSession.PullDetailChanged", error);
        }
    }

    /// <summary>The token seam (<see cref="HostingAccessToken"/>): the account's token from the profiles' credential
    /// store, off the UI thread; null before the profiles are bound. Never logged.</summary>
    private Task<string?> HostingAccessTokenAsync(
        HostingAccount account, Guid profileId, string? rejected, CancellationToken cancellationToken)
    {
        ProfileLibrary? library;
        lock (_gate)
            library = _profiles;
        return library is null
            ? Task.FromResult<string?>(null)
            : HostingTokens.AccessTokenAsync(account, profileId, library.Credentials, rejected).WaitAsync(cancellationToken);
    }

    /// <summary>The PRs tab's lists the sidebar shows (the Mac's <c>SidebarSections.pullRequestLists</c>), read from
    /// the prefs; called by the store off the UI thread.</summary>
    private IReadOnlyCollection<HostingList> ShownHostingLists()
    {
        IReadOnlyList<SidebarSectionId> ids = SidebarSections.Read(_preferences).Ids(SidebarTab.Prs);
        return [.. HostingLists.All.Where(list => ids.Any(id => id.Name() == list.RawValue))];
    }

    /// <summary>The store changed (any thread): <see cref="HostingChanged"/> is queued on the UI thread, once until it
    /// ran.</summary>
    private void OnHostingChanged()
    {
        if (Interlocked.Exchange(ref _hostingChangeQueued, 1) == 1)
            return;
        DispatcherQueue? dispatcher;
        lock (_gate)
            dispatcher = _dispatcher;
        if (dispatcher is null || !dispatcher.TryEnqueue(RaiseHostingChanged))
            Volatile.Write(ref _hostingChangeQueued, 0);
    }

    private void RaiseHostingChanged()
    {
        Volatile.Write(ref _hostingChangeQueued, 0);
        if (_disposed)
            return;
        try
        {
            HostingChanged?.Invoke();
        }
        catch (Exception error)
        {
            CrashLog.Recovered("RepoTabSession.HostingChanged", error);
        }
    }
}
