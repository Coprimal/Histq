// Ported from App/Repo/RepoSession.swift at ee39bcc: the tab's terminal and drawer state (1378-1383), the shell ended
// with the tab (1685) and the drawer rules (1690-1745: toggle, open, show, close, end, the exit reset). Windows: the
// shells of a window's tabs live here, not on the tab's RepoTabSession, which the layout's keep-alive unmount disposes.
using System.Diagnostics;
using Histq.App.Repo;
using Histq.App.Shell;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;

namespace Histq.App.Terminal;

/// <summary>A tab's terminal drawer: <paramref name="Shown"/> under the graph, its shell
/// (<paramref name="Session"/>, null until started and again after it exited or ended), and why the last start was
/// refused (<paramref name="Error"/>, the drawer's error line).</summary>
internal readonly record struct TerminalDrawerState(bool Shown, TerminalSession? Session, string? Error)
{
    /// <summary>The drawer shows but its shell has not started: it waits for a click into it.</summary>
    public bool IsPending => Shown && Session is null;
}

/// <summary>
/// One window's terminals: per tab id its drawer state and its shell (<see cref="TerminalSession"/>), which lives
/// through tab switches, the drawer's hiding and the layout's keep-alive unmount, and ends when its tab leaves the
/// window (closed, moved to another window, archived, its group closed), its tab's folder changes, or the window
/// closes. A shell that exits by itself closes its drawer; the next open starts a new one. UI thread (the window's),
/// except where said.
/// </summary>
internal sealed class WindowTerminals
{
    private readonly MainWindow _window;
    private readonly Dictionary<Guid, Entry> _tabs = [];
    private readonly DispatcherQueue _dispatcher;
    private Guid? _selected;

    /// <summary>The window is minimized: no drawer counts as shown, so a page whose frames stopped never pauses a
    /// shell (its back-pressure would wait for acks that do not come).</summary>
    private bool _minimized;

    /// <summary>The tab whose terminal had the keyboard focus when the window was minimized: once the window is
    /// restored and active it asks for the focus again (<see cref="WantsFocus"/>), as the Mac's window gives its first
    /// responder back. Null when the focus was elsewhere, so a restore never pulls it into the terminal.</summary>
    private Guid? _focusOnRestore;

    /// <summary>The window is the active one (its last Activated was not Deactivated).</summary>
    private bool _active;

    /// <summary><see cref="EndAll"/> ran (the window closed, File › Exit, neither of which can be cancelled by then):
    /// no drawer opens again, so an open queued after it starts no shell nobody would end.</summary>
    private bool _closed;

    public WindowTerminals(MainWindow window)
    {
        _window = window;
        _dispatcher = window.DispatcherQueue;
        // Every change: the presenter's state has no event of its own.
        window.AppWindow.Changed += (_, _) => OnWindowChanged();
        window.Activated += (_, args) => OnActivated(args.WindowActivationState);
    }

    /// <summary>The drawers' height in this window (the Mac's WindowModel.terminalHeight: per window, no preference);
    /// a drag of a drawer's handle sets it. UI thread.</summary>
    public double DrawerHeight { get; set; } = TerminalDrawer.DefaultDrawerHeight;

    /// <summary>A tab's drawer state changed (shown, started, ended, refused). UI thread.</summary>
    public event Action<Guid>? StateChanged;

    /// <summary>Tab <paramref name="tabId"/>'s drawer as it is now.</summary>
    public TerminalDrawerState StateOf(Guid tabId) =>
        _tabs.TryGetValue(tabId, out Entry? entry) ? new(entry.Shown, entry.Session, entry.Error) : default;

    /// <summary>
    /// The toolbar's Terminal button, View › Show Terminal and Ctrl+`: a started, shown drawer hides; a pending one
    /// starts its shell (the user asked for the terminal); a hidden one shows and starts.
    /// </summary>
    public void Toggle(Guid tabId)
    {
        TerminalDrawerState state = StateOf(tabId);
        if (state.Shown && !state.IsPending)
            Close(tabId);
        else
            Open(tabId);
    }

    /// <summary>
    /// Shows the drawer in this frame and, the first time, starts its shell once the tab's profile is known
    /// (<see cref="RepoTabSession.StartTerminalAsync"/>, off the UI thread); a refusal shows in the drawer
    /// (<see cref="TerminalDrawerState.Error"/>). Only for what the user asked: the toolbar, Ctrl+`, a click into a
    /// pending drawer. The terminal takes the keyboard focus once its page is ready and shows
    /// (<see cref="WantsFocus"/>; RepoSession.openTerminal's wantsFocus at ee39bcc). Nothing for a tab without a
    /// mounted repo layout.
    /// </summary>
    public void Open(Guid tabId)
    {
        if (_window.SessionOf(tabId) is not { } repo || EntryFor(tabId) is not { } entry)
            return;
        if (entry.Session is null)
        {
            var session = new TerminalSession(repo.TerminalFolder);
            entry.Session = session;
            entry.Error = null;
            // `exit` in the shell: the drawer closes, and the next open starts a new shell.
            session.Exited += _ => _dispatcher.TryEnqueue(() => OnExited(tabId, session));
            _ = StartAsync(tabId, repo, session);
        }

        entry.Shown = true;
        entry.WantsFocus = true;
        Update(tabId, entry);
    }

    /// <summary>Settings › Terminal "Open terminal with each new tab": shows the drawer without starting a shell (a
    /// running one just shows), so the repo's own config never runs only because a tab opened.</summary>
    public void Show(Guid tabId)
    {
        if (EntryFor(tabId) is not { } entry)
            return;
        entry.Shown = true;
        Update(tabId, entry);
    }

    /// <summary>Hides the drawer; the shell keeps running. A focus request not taken yet is dropped.</summary>
    public void Close(Guid tabId)
    {
        if (!_tabs.TryGetValue(tabId, out Entry? entry) || !entry.Shown)
            return;
        entry.Shown = false;
        entry.WantsFocus = false;
        Update(tabId, entry);
    }

    /// <summary>An explicit <see cref="Open"/> of tab <paramref name="tabId"/>'s shown drawer still asks for the
    /// keyboard focus; the drawer gives it once its page has replayed and shows, then calls <see cref="FocusGiven"/>
    /// (TerminalPanel.swift focusIfRequested at ee39bcc).</summary>
    public bool WantsFocus(Guid tabId) => _tabs.TryGetValue(tabId, out Entry? entry) && entry.WantsFocus && entry.Shown;

    /// <summary>The terminal took the focus <see cref="WantsFocus"/> asked for: the request is gone.</summary>
    public void FocusGiven(Guid tabId)
    {
        if (_tabs.TryGetValue(tabId, out Entry? entry))
            entry.WantsFocus = false;
    }

    /// <summary>An app key pressed in a focused terminal page (its <c>shortcut</c> message,
    /// <see cref="Accelerators.RunTerminalShortcut"/>): runs in this window.</summary>
    public void RunShortcut(string name) => Accelerators.RunTerminalShortcut(_window, name);

    /// <summary>
    /// Brings the shells in line with the window's tabs; <see cref="Shell.TabContentHost.Sync"/> calls it after every
    /// change. A tab no longer in <paramref name="liveTabIds"/> (the window's tab model: closed, moved to another
    /// window, archived, its group closed), or whose folder (<paramref name="pathOf"/>) is no longer its shell's, ends
    /// its shell and forgets its drawer; a layout unmounted to keep fewer alive is still in the model, so its shell
    /// lives on. Only <paramref name="selectedTabId"/>'s shown drawer takes output.
    /// </summary>
    public void Reconcile(IReadOnlyCollection<Guid> liveTabIds, Guid? selectedTabId, Func<Guid, string?> pathOf)
    {
        _selected = selectedTabId;
        if (_tabs.Count == 0)
            return;
        var live = liveTabIds as IReadOnlySet<Guid> ?? new HashSet<Guid>(liveTabIds);
        foreach ((Guid id, Entry entry) in _tabs.ToList())
        {
            if (!live.Contains(id) || !string.Equals(pathOf(id), entry.Folder, StringComparison.Ordinal))
            {
                _tabs.Remove(id);
                entry.Session?.End();
                StateChanged?.Invoke(id);
                continue;
            }

            ApplyShown(id, entry);
        }
    }

    /// <summary>Ends every shell (the window closes, File › Exit): the state is dropped here, each shell ends off the
    /// UI thread (<see cref="TerminalSession.End"/> never blocks), and nothing waits for them. From then on no drawer
    /// opens or shows.</summary>
    public void EndAll()
    {
        _closed = true;
        List<TerminalSession> sessions = [.. _tabs.Values.Select(entry => entry.Session).OfType<TerminalSession>()];
        List<Guid> ids = [.. _tabs.Keys];
        _tabs.Clear();
        sessions.ForEach(session => session.End());
        ids.ForEach(id => StateChanged?.Invoke(id));
    }

    /// <summary>Tab <paramref name="tabId"/>'s entry, made with its folder as the tab model has it (what
    /// <see cref="Reconcile"/> compares); null for a tab without a folder or not in the window, and after
    /// <see cref="EndAll"/>.</summary>
    private Entry? EntryFor(Guid tabId)
    {
        if (_closed)
            return null;
        if (_tabs.TryGetValue(tabId, out Entry? entry))
            return entry;
        if (_window.Tabs.Tabs.FirstOrDefault(tab => tab.Id == tabId)?.Path is not { } path)
            return null;
        entry = new Entry(path);
        _tabs[tabId] = entry;
        return entry;
    }

    /// <summary>The start once the profile is known; a refusal (or the tab's layout gone meanwhile, which leaves the
    /// drawer pending) drops the session, unless it was replaced or ended first.</summary>
    private async Task StartAsync(Guid tabId, RepoTabSession repo, TerminalSession session)
    {
        string? error;
        try
        {
            error = await repo.StartTerminalAsync(session);
        }
        catch (OperationCanceledException)
        {
            error = null;
        }
        catch (Exception e)
        {
            Trace.WriteLine($"Histq: the terminal did not start: {e.GetType().Name}");
            error = "The terminal did not start.";
        }

        if (session.IsStarted || !_tabs.TryGetValue(tabId, out Entry? entry) || !ReferenceEquals(entry.Session, session))
            return;
        session.End();
        entry.Session = null;
        entry.Error = error;
        Update(tabId, entry);
    }

    /// <summary>The shell exited by itself: its drawer closes and the session goes (when it is still the tab's).</summary>
    private void OnExited(Guid tabId, TerminalSession session)
    {
        if (!_tabs.TryGetValue(tabId, out Entry? entry) || !ReferenceEquals(entry.Session, session))
            return;
        entry.Session = null;
        entry.Shown = false;
        entry.WantsFocus = false;
        Update(tabId, entry);
    }

    private void Update(Guid tabId, Entry entry)
    {
        ApplyShown(tabId, entry);
        StateChanged?.Invoke(tabId);
    }

    /// <summary>The session takes output only while its tab is selected, its drawer shown and the window not
    /// minimized.</summary>
    private void ApplyShown(Guid tabId, Entry entry)
    {
        if (entry.Session is { } session)
            session.IsShown = entry.Shown && tabId == _selected && !_minimized;
    }

    /// <summary>The window was minimized or restored: every drawer's shown state follows. A terminal that had the
    /// keyboard focus at the minimize asks for it again once the window is restored and active
    /// (<see cref="RestoreFocus"/>): left to the window's own restore, its page did not get the keys again (the M11
    /// exit run: a hollow cursor until a click into the drawer).</summary>
    private void OnWindowChanged()
    {
        bool minimized =
            _window.AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized };
        if (minimized == _minimized)
            return;
        _minimized = minimized;
        // Asked before the drawers stop showing (a page not shown drops its focus state).
        if (minimized)
        {
            _focusOnRestore = _selected is { } selected && TerminalWebView.HasFocus(_window.Content?.XamlRoot)
                ? selected
                : null;
        }

        foreach ((Guid id, Entry entry) in _tabs.ToList())
            ApplyShown(id, entry);
        RestoreFocus();
    }

    /// <summary>The window became active or inactive. Restored without being activated (Win+D twice while another app
    /// was in front), the terminal waits for the window's next activation from the keyboard or the taskbar; a click
    /// into the window drops the wish (the user chose where the keys go).</summary>
    private void OnActivated(WindowActivationState state)
    {
        _active = state != WindowActivationState.Deactivated;
        if (state == WindowActivationState.PointerActivated && !_minimized)
            _focusOnRestore = null;
        RestoreFocus();
    }

    /// <summary>Restored and active: the terminal that had the focus at the minimize asks for it again, when its tab is
    /// still selected and its drawer shown with its shell (the drawer's bounded focus attempt, whose input watch drops
    /// it on a click or Tab elsewhere).</summary>
    private void RestoreFocus()
    {
        if (_minimized || !_active || _focusOnRestore is not { } tabId)
            return;
        _focusOnRestore = null;
        if (tabId == _selected && _tabs.TryGetValue(tabId, out Entry? entry) && entry is { Shown: true, Session: not null })
        {
            entry.WantsFocus = true;
            Update(tabId, entry);
        }
    }

    private sealed class Entry(string folder)
    {
        /// <summary>The tab's folder when the entry was made: a tab whose folder changes ends its shell.</summary>
        public string Folder { get; } = folder;

        public bool Shown { get; set; }

        /// <summary>An explicit open asked for the keyboard focus, not given yet.</summary>
        public bool WantsFocus { get; set; }

        public TerminalSession? Session { get; set; }

        public string? Error { get; set; }
    }
}
