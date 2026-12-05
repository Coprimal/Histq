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
//   load at once yet (the Mac's `onChange(of: pullRequestLists)`): it comes with the PRs tab (phase 8), as does the
//   caller of SetPrsTabShown.
// - The store's Changed comes on a thread-pool thread: HostingChanged is raised on the UI thread, at most one queued.
// - QA builds with `-HistqGitHubStub YES` give the Source the GitHub stub's client and repository (the Mac's
//   `isStub`, GitHubDriver), so no profile or token is read.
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
        if (_hosting is not { } store)
            return;
        store.Changed -= OnHostingChanged;
        store.Stop();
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
