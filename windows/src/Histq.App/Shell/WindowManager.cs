using System.Diagnostics;
using System.Runtime.InteropServices;
using Histq.App.AI;
using Histq.App.AI.Chat;
using Histq.App.Graph;
using Histq.App.Onboarding;
using Histq.App.Palette;
using Histq.App.Repo;
using Histq.App.Settings;
using Histq.App.Shell.Dialogs;
using Histq.App.Shell.Tabs;
using Histq.App.Sidebar;
using Histq.App.Support;
using Histq.Core;
using Histq.Platform.IO;
using Histq.Platform.SystemServices;
using Histq.Platform.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Histq.App.Shell;

/// <summary>
/// The app's windows (ported from the window lifecycle of App/Window/WindowModel.swift and its AppDelegate at 6fa6d40):
/// each saved window of the session comes back with its tabs, New Window (Ctrl+Shift+N) opens one with a Welcome tab
/// (in the current window's workspace), and every change saves the session (<see cref="SessionStore"/>). Closing a
/// window that is not the last removes it from the session, as on macOS. Closing the last one quits: the session is
/// saved with it, so the next launch brings it back (a Windows deviation: on macOS the app outlives its last window, on
/// Windows the last window's X is how users quit). File › Exit (<see cref="QuitAll"/>) saves the session with every open
/// window, then closes them. A repo opens through <see cref="OpenRepo"/> (the repo dropdown's and the Welcome page's
/// recent repos, the folder picker of Open…). A tab moves to another window through <see cref="MoveTab"/> (Move Tab to
/// Window ›, a tab dragged onto another window), refused first when it must stay (<see cref="MoveRefusal"/>).
/// <para>
/// A window is Untitled (its tabs are the user's own, <see cref="WindowTabs.ForUserTabs"/>, kept in
/// <c>session.json</c>) or belongs to an open workspace (<see cref="MainWindow.Workspace"/>; its tabs may come from a
/// received <c>.histqws</c>, so it uses the guarded <see cref="WindowTabs()"/> and never probes a UNC or device
/// folder). A workspace's windows are written to its file, their frames, selection and collapsed groups to
/// <c>session.json</c> as its <see cref="WorkspaceLayout"/>; the workspace commands are in WorkspaceCommands.cs.
/// </para>
/// The preferences (the recent repos and workspaces among them) are written on a worker, one write after the other
/// (<see cref="Persist"/>), never on the UI thread: a write fsyncs preferences.json.
/// </summary>
internal sealed partial class WindowManager
{
    private static readonly IReadOnlySet<string> NoneMissing = new HashSet<string>();

    /// <summary>How long quitting waits for the queued preference writes.</summary>
    private static readonly TimeSpan WriteFlushTimeout = TimeSpan.FromSeconds(5);

    /// <summary>How long a window closing under the onboarding waits for its demo's removal
    /// (<see cref="EndOnboardingForCloseAsync"/>).</summary>
    private static readonly TimeSpan DemoRemovalTimeout = TimeSpan.FromSeconds(5);

    private readonly SessionStore _store;

    /// <summary>The layouts of the workspaces not open now, at most one per file, each with its own <c>open</c>: read at
    /// launch and written back, so a capture never drops them. Opening a workspace takes its entry out; closing one puts
    /// it back with <c>open</c> false.</summary>
    private readonly List<WorkspaceLayout> _layouts;

    /// <summary>The open workspaces; their windows point to them.</summary>
    private readonly List<WorkspaceDocument> _workspaces = [];

    /// <summary>The open windows, the front one first.</summary>
    private readonly List<MainWindow> _windows = [];

    /// <summary>Each tab's Activity log with the folder it was kept for, for the tab's lifetime (M11 task 10.3): its
    /// mounted session logs into it (<see cref="RepoTabSession.UseActivityLog"/>), so an unmount to keep fewer layouts
    /// alive does not lose it; dropped once no window has the tab (closed, archived, its window closed). UI
    /// thread.</summary>
    private readonly Dictionary<Guid, (string Path, List<ActivityEntry> Log)> _activityLogs = [];

    /// <summary>A drop of the logs of tabs gone is queued (<see cref="DropGoneActivityLogs"/>).</summary>
    private bool _activityDropQueued;

    /// <summary>The last window's <see cref="MainWindow.Sequence"/>.</summary>
    private long _sequence;

    /// <summary>File › Exit is closing the windows: the session is saved with all of them, and their closes no longer
    /// change it.</summary>
    private bool _quitting;

    /// <summary>File › Exit is asking about unsaved editor text (<see cref="QuitAllAsync"/>): another Exit is
    /// dropped. UI thread.</summary>
    private bool _askingToQuit;

    /// <summary>A folder, file or git picker is open (one at a time).</summary>
    private bool _picking;

    /// <summary>The Settings window while it is open (<see cref="OpenSettings"/>); never in <see cref="_windows"/>.</summary>
    private SettingsWindow? _settings;

    /// <summary>The windows whose tab or window close, Exit or Close Workspace is asking about unsaved editor text
    /// (<see cref="AskThenAsync"/>): another close there that would ask too is dropped. UI thread.</summary>
    private readonly HashSet<MainWindow> _askingToClose = [];

    /// <summary>The last preference write queued (<see cref="Persist"/>); it never faults.</summary>
    private Task _writes = Task.CompletedTask;

    /// <summary>The repo key reads and folder checks started and not yet applied (<see cref="Tracked"/>).</summary>
    private int _pendingChecks;

    /// <summary>Where the windows' tabs show; read on first use (<see cref="CurrentTabPosition"/>).</summary>
    private TabPosition? _tabPosition;

    /// <summary>The repo layouts' side panel widths (<see cref="PanelWidths"/>), shared by every window.</summary>
    private PanelWidths _panelWidths;

    /// <summary>The repo layouts' preset, the one Focus returns to, the side panels' toggles, Stacked's split and
    /// Columns' widths (<see cref="CurrentLayoutPreset"/> and the others), shared by every window: read at launch, then
    /// changed here in the click's call, before their write.</summary>
    private LayoutPreset _layoutPreset;

    private LayoutPreset _presetBeforeFocus;
    private bool _showSidebar;
    private bool _showDetail;
    private double _stackedSplit;
    private ColumnsWidths _columnsWidths;

    /// <summary>The graphs' column widths and shown columns (<see cref="GraphColumns"/>), shared by every window.</summary>
    private GraphColumnSettings _graphColumns;

    /// <param name="store">Saves the session; <see cref="Restore"/> turns its capture on.</param>
    /// <param name="workspaces">The workspace layouts read at launch: those still <c>open</c> reopen, the others are
    /// saved back while their file is in Recent Workspaces.</param>
    /// <param name="preferences">The app's preferences; written only through <see cref="Persist"/>.</param>
    /// <param name="recentRepos">The recent repos, shared by every window, kept in <paramref name="preferences"/>.</param>
    public WindowManager(
        SessionStore store, IReadOnlyList<WorkspaceLayout>? workspaces, Preferences preferences, RecentRepos recentRepos)
    {
        _store = store;
        _layouts = [.. workspaces ?? []];
        Preferences = preferences;
        RecentRepos = recentRepos;
        RecentWorkspaces = new RecentRepos(preferences, PrefKey.RecentWorkspaces);
        // Read here, before any preference write is queued, so it never waits on one.
        _panelWidths = PanelWidths.Decode(preferences.Get<string>(PrefKey.PanelWidths));
        _layoutPreset = LayoutPreset.Current(preferences);
        _presetBeforeFocus = LayoutPreset.Resolve(preferences.Get<string>(PrefKey.PresetBeforeFocus));
        _showSidebar = preferences.Get<bool>(PrefKey.ShowSidebar);
        _showDetail = preferences.Get<bool>(PrefKey.ShowDetail);
        _stackedSplit = preferences.Get<double>(PrefKey.StackedSplit);
        _columnsWidths = ColumnsWidths.Decode(preferences.Get<string>(PrefKey.ColumnsWidths));
        _graphColumns = GraphColumnSettings.Read(preferences);
        GraphLook look = GraphLook.Read(preferences);
#if HISTQ_QA
        // The Mac's DEBUG -HistqAvatarMode (AvatarStore.resolveMode at 76522de): wins over the preference for the run,
        // never saved; a mode picked in Settings is saved and wins from then on.
        if (QaFlags.AvatarModeFlag is { } avatarMode)
            look = look with { AvatarMode = avatarMode };
#endif
        GraphLook = look with { AuthorEmojis = AuthorEmojiDialog.Capped(look.AuthorEmojis) };
        SidebarSections = SidebarSections.Read(preferences);
        // Its stored keys are read off the UI thread; the defaults until then.
        Shortcuts = new ShortcutStore(this, DispatcherQueue.GetForCurrentThread());
        // Read now, off the UI thread, so the first tabs find their profile without waiting long.
        ProfileLibrary = new ProfileLibrary(
            ProfileStore.FileFor(((App)Application.Current).StatePaths.Root), DispatcherQueue.GetForCurrentThread(),
            new CredentialStore());
        ProfileLibrary.LoadIfNeeded();
#if HISTQ_QA
        // -HistqAIStub YES|error (state-dir runs): every AI request is answered in process, from before any window opens.
        AIStub.Install(((App)Application.Current).StatePaths);
#endif
        // The AI keys (Histq/ai.<provider>) live in the same Credential Manager store; the AI setup reads its
        // preferences now, as the rest of this constructor does.
        AIKeys.Configure(ProfileLibrary.Credentials);
        AISetup.Start(this);
        // The AI chat's settings catalog: its values are read off the UI thread. A card's Open / Show in Settings
        // opens the row's page, scrolled to the row and flashed.
        AISettingsCatalog.Start(this);
        AISettingsCatalog.RevealRequested += location =>
            RevealSetting(location.PaneId, location.RowId, location.Group);
        _store.WriteResult = OnWorkspaceWritten;
    }

    /// <summary>A column's width or shown state changed in a graph: every graph takes the new settings.</summary>
    public event EventHandler? GraphColumnsChanged;

    /// <summary>The graphs' column widths and shown columns (graphColumnWidths, graphShowMessage, graphShowAuthor,
    /// graphShowDate), one value for every tab and window, as on the Mac.</summary>
    internal GraphColumnSettings GraphColumns => _graphColumns;

    /// <summary>The graphs' row density, lane colors, date format, worktree fading, avatars and authors' emojis: read at
    /// launch, then changed through <see cref="SetRowDensity"/>, <see cref="SetLaneColors"/>,
    /// <see cref="SetDateFormat"/>, <see cref="SetFadeOtherWorktrees"/>, <see cref="SetAvatarMode"/> and
    /// <see cref="SetAuthorEmoji"/>, every graph told through <see cref="GraphLookChanged"/>; what an open tab follows is
    /// in <see cref="Histq.App.Graph.GraphLook"/>.</summary>
    internal GraphLook GraphLook { get; private set; }

    /// <summary><see cref="GraphLook"/> changed (its row density, lane colors, date format, worktree fading, avatar mode
    /// or an author's emoji): every graph takes it (see <see cref="GraphLook"/> for what an open graph follows).</summary>
    public event EventHandler? GraphLookChanged;

    /// <summary>The sidebars' card order and hidden cards (sidebarSectionOrder, hiddenSidebarSections), as read at
    /// launch, then changed through <see cref="SetSidebarSections"/>, which every sidebar follows
    /// (<see cref="SidebarSectionsChanged"/>).</summary>
    internal SidebarSections SidebarSections { get; private set; }

    /// <summary><see cref="SidebarSections"/> changed (Settings › Appearance › Sidebar): every sidebar takes it. UI
    /// thread.</summary>
    internal event EventHandler? SidebarSectionsChanged;

    /// <summary>The app's keyboard shortcuts, one set for every window (the Mac's ShortcutStore.shared).</summary>
    internal ShortcutStore Shortcuts { get; }

    /// <summary>A divider drag ended and changed <see cref="PanelWidths"/>: every repo layout takes the new widths.</summary>
    public event EventHandler? PanelWidthsChanged;

    /// <summary>The repo layouts' stored side panel widths (the panelWidths preference, as on the Mac one value for
    /// every tab and window), before they are fitted in a layout's width.</summary>
    public PanelWidths PanelWidths => _panelWidths;

    /// <summary>The open windows, the front one first.</summary>
    public IReadOnlyList<MainWindow> Windows => _windows;

    /// <summary>The app's preferences. Read them off the UI thread (a write holds their lock while it saves the file);
    /// change them only through <see cref="SetPreference"/>.</summary>
    public Preferences Preferences { get; }

    /// <summary>The repositories opened lately, most recent first (one list for every window). Read on the UI thread;
    /// changed on the write worker (<see cref="OpenRepo"/>), which swaps in a new list.</summary>
    public RecentRepos RecentRepos { get; }

    /// <summary>The workspace files opened lately by identity key, most recent first (File › Recent Workspaces). Read
    /// on the UI thread; changed only on the write worker (Add, Clear), which swap in a new list.</summary>
    public RecentRepos RecentWorkspaces { get; }

    /// <summary>The profiles every window shares (profiles.json) and their account tokens; read at launch.</summary>
    internal ProfileLibrary ProfileLibrary { get; }

    /// <summary>
    /// Opens the windows of <paramref name="loaded"/>: the Untitled ones and those of every workspace that was open,
    /// each workspace read off the UI thread first (one that cannot be read is logged and skipped, its layout kept
    /// <c>open</c> for the next launch); the front saved window ends in front, one with a Welcome tab when there is
    /// none. Then turns the session's capture on. The task ends once the windows are open (at once without a
    /// workspace to read); it never faults.
    /// </summary>
    public Task Restore(SessionStore.Loaded? loaded)
    {
        List<string> reopen = _layouts.Where(layout => layout.Open).Select(layout => layout.Path).ToList();
        if (reopen.Count == 0)
        {
            Place(loaded, []);
            return Task.CompletedTask;
        }

        return RestoreWithWorkspacesAsync(loaded, reopen);
    }

    /// <summary>New Window: one Welcome tab, in front, in <paramref name="from"/>'s workspace (the Mac's New Window),
    /// else Untitled. None from a workspace window whose workspace is closing (<see cref="LeavesItsWorkspace"/>).</summary>
    public void NewWindow(MainWindow? from = null)
    {
        if (_quitting || LeavesItsWorkspace(from))
            return;
        Open(null, null, OpenWorkspaceOf(from));
        _store.Schedule();
    }

    /// <summary>
    /// Move Group to New Window and a closed group's Open Group in New Window (<see cref="WindowTabs.GroupWindow"/>) of
    /// <paramref name="source"/>: a new window of its workspace (guarded like it) or Untitled, in front, with the
    /// group's tabs in the group (same id, name and color) and its tab <see cref="WindowTabs.GroupWindow.Selected"/>
    /// selected; the system places it. Its folders are then checked off the UI thread, as a reopened tab's are (a
    /// folder gone shows "Repo not found").
    /// </summary>
    public void OpenGroupWindow(MainWindow source, WindowTabs.GroupWindow group)
    {
        // Refused from a workspace window whose workspace is closing: its tabs may be received ones, which must never
        // reach an Untitled window (the user's own, unguarded probes). The group is dropped with the closing window;
        // the workspace file already has it (Close Workspace wrote it for the last time before closing its windows).
        if (_quitting || group.Tabs.Count == 0 || LeavesItsWorkspace(source))
            return;
        int selected = Math.Clamp(group.Selected, 0, group.Tabs.Count - 1);
        MainWindow window = Open(
            null, model => model.Restore(group.Tabs, selected, group.Missing, [group.Group], checking: group.Checking),
            OpenWorkspaceOf(source));
        List<(Guid Id, string Path)> folders = [.. window.Tabs.Tabs
            .Where(tab => tab.Path is not null).Select(tab => (tab.Id, tab.Path!))];
        if (folders.Count > 0)
            _ = Tracked(CheckFoldersAsync(window, folders));
        _store.Schedule();
    }

    /// <summary>Runs when the last window has closed and Histq is ending (the updater applies a Ready update then).
    /// UI thread; set by the app.</summary>
    internal Action? QuitHook { get; init; }

    /// <summary>Runs <see cref="QuitHook"/>; a failing hook never keeps Histq open.</summary>
    private void RunQuitHook()
    {
        try
        {
            QuitHook?.Invoke();
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Quit hook", error);
        }
    }

    /// <summary>Brings the front window forward (a second launch handed its activation here).</summary>
    public void BringForward()
    {
        if (_windows.Count > 0)
            Show(_windows[0]);
    }

    /// <summary>Brings <paramref name="window"/> forward, restored when it is minimized (Window menu).</summary>
    public void Show(MainWindow window)
    {
        if (window.AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
            presenter.Restore();
        window.Activate();
    }

    /// <summary>
    /// Settings… and Ctrl+,: the app's one Settings window, showing <paramref name="pane"/> (a
    /// <see cref="SettingsPanes"/> id; null or unknown: the pane shown last, General at first). Open already, it comes
    /// forward (restored when minimized) at that pane. It never blocks or closes a main window, its close never quits,
    /// and it closes with the last main window (<see cref="OnClosed"/>), so the process can exit. None while quitting
    /// or with no main window. UI thread.
    /// </summary>
    public void OpenSettings(string? pane = null) => ShowSettings(pane)?.Select(pane);

    /// <summary>
    /// The AI chat's Show / Open in Settings (and M11's settings search): the Settings window opened or brought forward
    /// as <see cref="OpenSettings"/> does, on <paramref name="pane"/>, in this call; then its row
    /// <paramref name="row"/> (else the group <paramref name="group"/>, else the page) is scrolled to and flashed once
    /// the page shows it (<see cref="SettingsWindow.Reveal"/>). UI thread.
    /// </summary>
    internal void RevealSetting(string pane, string? row, string? group) =>
        ShowSettings(pane)?.Reveal(pane, row, group);

    /// <summary>The Settings window, opened on <paramref name="pane"/> or brought forward (restored when minimized);
    /// the caller selects its pane. Null while quitting or with no main window.</summary>
    private SettingsWindow? ShowSettings(string? pane)
    {
        if (_quitting || _windows.Count == 0)
            return null;
        if (_settings is { } open)
        {
            if (open.AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
                presenter.Restore();
            open.Activate();
            return open;
        }

        var window = new SettingsWindow(this, pane, _windows[0]);
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_settings, window))
                _settings = null;
        };
        _settings = window;
        window.Activate();
        return window;
    }

    /// <summary>Closes the Settings window, if open: the last main window closed.</summary>
    private void CloseSettings()
    {
        if (_settings is not { } settings)
            return;
        _settings = null;
        try
        {
            settings.Close();
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Settings close", error);
        }
    }

    /// <summary>
    /// File › Exit: saves the session with every open window (so the next launch brings them all back, each open
    /// workspace too), then closes them; unsaved editor text asks first (<see cref="QuitAllAsync"/>). Closing one window
    /// by itself removes it from the session instead (<see cref="OnClosed"/>).
    /// </summary>
    public void QuitAll() => _ = QuitAllAsync();

    /// <summary><see cref="QuitAll"/>: true when the quit went ahead. Every window with unsaved editor text asks first, one by one (front first); a
    /// Cancel stops the quit, so a later Exit asks again. A quit asking already, or under way, is not entered again.
    /// <see cref="_quitting"/> is set only once none is left with unsaved text, so the windows stay usable, and close as
    /// before, while the prompts are up.</summary>
    public async Task<bool> QuitAllAsync()
    {
        if (_quitting || _askingToQuit)
            return false;
        _askingToQuit = true;
        try
        {
            // A running onboarding ends before the windows close, its demo removed first (bounded): the process exits
            // after them. Asked again after that wait (text may have been typed meanwhile), so the quit goes on with no
            // await after the last ask.
            while (true)
            {
                if (!await AskEveryWindowAsync(() => _windows))
                    return false;
                List<MainWindow> onboarding = [.. _windows.Where(Accelerators.IsOnboarding)];
                if (onboarding.Count == 0)
                    break;
                // Not hidden: a Cancel of the next ask keeps the window.
                foreach (MainWindow window in onboarding)
                    await EndOnboardingForCloseAsync(window, hide: false);
            }
        }
        catch (Exception error)
        {
            // Not awaited (QuitAll): the quit stops, as a Cancel does; a later Exit asks again.
            CrashLog.Recovered("Exit (kept)", error);
            return false;
        }
        finally
        {
            _askingToQuit = false;
        }

        _quitting = true;
        // No Cancel can come now: every shell ends first, off the UI thread, and the quit does not wait for them.
        foreach (MainWindow window in _windows)
            EndTerminals(window);
        try
        {
            _store.Flush();
        }
        catch (Exception error)
        {
            // Not awaited: an exception here would go unobserved. The quit goes on.
            CrashLog.Recovered("Exit (session not saved)", error);
        }

        try
        {
            FlushWrites();
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Exit (preferences not saved)", error);
        }

        // Each window in its own try: one that fails to close never keeps the others open.
        bool failed = false;
        foreach (MainWindow window in _windows.ToList())
        {
            try
            {
                window.CloseConfirmed();
            }
            catch (Exception error)
            {
                failed = true;
                CrashLog.Recovered("Exit (window kept)", error);
            }
        }

        // The quit could not complete: the windows left stay usable, and a later Exit tries again.
        if (failed)
            _quitting = false;
        return !failed;
    }

    /// <summary>
    /// Open… and the Welcome page's Open folder: a folder picker owned by <paramref name="window"/>; the picked folder
    /// opens there at once (<see cref="OpenRepo"/>), as on the Mac: it is not probed first, and a folder that is not a
    /// git repository says so in its graph area (the repo layout's load).
    /// </summary>
    public void ChooseFolder(MainWindow window) => _ = ChooseFolderAsync(window);

    /// <summary>
    /// Opens the repository at <paramref name="path"/> in <paramref name="window"/> at once (its tab when one has it,
    /// the selected Welcome tab filled, else a new tab: <see cref="WindowTabs.OpenTab"/>), then puts it first in the
    /// recent repos on the write worker, as the Mac's openTab: a pick from a recent list is never probed first. Its
    /// archive entry popping out asks first about the popped-out tab's unsaved editor text
    /// (<see cref="TryOpenArchivedAsync(MainWindow, Func{WindowTabs, bool}, Action{WindowTabs})"/>); a Cancel opens
    /// nothing. A new tab or a filled Welcome tab shows its terminal drawer when the user wants one with each new tab
    /// (<see cref="ShowTerminalOnceOpenedAsync"/>).
    /// </summary>
    public void OpenRepo(MainWindow window, string path)
    {
        // Not async here: with nothing to ask, a failure is thrown in this call, as before.
        Guid? opened = null;
        Task<bool> open = TryOpenArchivedAsync(window, model => model.OpensArchived(path), model =>
        {
            Dictionary<Guid, string?> before = model.Tabs.ToDictionary(tab => tab.Id, tab => tab.Path);
            model.OpenTab(path);
            opened = NewlyOpened(model, before);
        });
        _ = ShowTerminalOnceOpenedAsync(window, open, () => opened);
        _ = AddRecentOnceOpenedAsync(open, path);
    }

    /// <summary>The tab an open selected when it is new or a Welcome tab it filled (<paramref name="before"/>: each
    /// tab's folder before the open); null for a tab that already had the folder or an archived tab popped
    /// out.</summary>
    private static Guid? NewlyOpened(WindowTabs model, Dictionary<Guid, string?> before) =>
        model.SelectedTabId is { } selected && (!before.TryGetValue(selected, out string? path) || path is null)
        && model.Tabs.FirstOrDefault(tab => tab.Id == selected) is { Archived: false }
            ? selected
            : null;

    /// <summary>
    /// Settings › Terminal "Open terminal with each new tab" (WindowModel.swift 621-623 at ee39bcc): once
    /// <paramref name="opened"/> ran, the tab the user opened (<paramref name="tab"/>: new, or a Welcome tab filled)
    /// shows its drawer with the placeholder, its shell not started
    /// (<see cref="Terminal.WindowTerminals.Show"/>), and the graph keeps the keyboard. Restored tabs never come here.
    /// UI thread.
    /// </summary>
    private async Task ShowTerminalOnceOpenedAsync(MainWindow window, Task<bool> opened, Func<Guid?> tab)
    {
        try
        {
            if (await opened && tab() is { } id && _windows.Contains(window)
                && Preferences.Get<bool>(PrefKey.TerminalOpenWithNewTab))
            {
                window.Terminals.Show(id);
            }
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Open terminal with the new tab (not shown)", error);
        }
    }

    /// <summary>
    /// Repository › Clone… (the Mac's File › Clone…, App/HistqApp.swift 1766 at 888c259): the Clone dialog
    /// (<see cref="CloneDialog"/>) over <paramref name="window"/> at once, the clone run in it off the UI thread (the
    /// window's close stops it). Once it went through, the repo opens in a tab of that window (<see cref="OpenRepo"/>:
    /// the selected Welcome tab filled, else a new tab) and a failed submodule step shows the "Cloning submodules
    /// failed" warning; a failed clone shows "Clone failed" with git's words (redacted), a stopped one a warning only
    /// when its unfinished folder could not be removed. <paramref name="context"/> replaces what the clone runs as (QA:
    /// a probe's SSH key); null: <see cref="CloneContextAsync"/>. UI thread; never throws; ends once the dialog closed
    /// and the repo's tab was asked for.
    /// </summary>
    internal async Task CloneAsync(MainWindow window, Func<CancellationToken, Task<CloneContext>>? context = null)
    {
        using var closed = new CancellationTokenSource();
        void OnClosed(object sender, WindowEventArgs args) => closed.Cancel();
        window.Closed += OnClosed;
        try
        {
            if (window.Content?.XamlRoot is not { } root)
                return;
            CloneOutcome? outcome = await CloneDialog.AskAsync(root, CloneRequest(window, closed.Token, context));
            // The await resumes on the UI thread; the window may have closed meanwhile.
            if (outcome is null || _quitting || !_windows.Contains(window))
                return;
            FinishClone(window, outcome, folder => OpenRepo(window, folder));
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Clone (not run)", error);
        }
        finally
        {
            window.Closed -= OnClosed;
        }
    }

    /// <summary>What a clone form of <paramref name="window"/> is made with (the Clone dialog, a Welcome tab's Clone card:
    /// <see cref="Welcome.WelcomeState"/>): the default location, the window's folder picker, what the clone runs as
    /// (<paramref name="context"/>, else <see cref="CloneContextAsync"/>), <paramref name="closed"/> as the host's close,
    /// the profiles for the GitHub source and Settings › Integrations. UI thread.</summary>
    internal CloneDialogRequest CloneRequest(
        MainWindow window, CancellationToken closed, Func<CancellationToken, Task<CloneContext>>? context = null) =>
        new(DefaultCloneParent(), () => PickFolderAsync(window), context ?? CloneContextAsync, closed, ProfileLibrary,
            () => OpenSettings("integrations"));

    /// <summary>How a clone that ended shows in <paramref name="window"/>, for the Clone dialog and a Welcome tab's Clone
    /// card alike: a clone opens (<paramref name="open"/>) and a failed submodule step shows the "Cloning submodules
    /// failed" warning; a failed clone shows "Clone failed" with git's words (redacted), a stopped one a warning only
    /// when its unfinished folder could not be removed. UI thread; the caller checked the window is still open.</summary>
    private void FinishClone(MainWindow window, CloneOutcome outcome, Action<string> open)
    {
        switch (outcome)
        {
            case CloneOutcome.Cloned cloned:
                open(cloned.Folder);
                if (cloned.SubmoduleWarning is { } warning)
                    ShowCloneToast(window, ToastKind.Warning, "Cloning submodules failed", warning, null);
                break;
            case CloneOutcome.Failed failed:
                ShowCloneToast(window, ToastKind.Failure, "Clone failed", failed.Leftover, failed.Message);
                break;
            case CloneOutcome.Stopped { Leftover: { } leftover }:
                ShowCloneToast(window, ToastKind.Warning, "Clone stopped", leftover, null);
                break;
        }
    }

    /// <summary>
    /// A Welcome tab's clone ended (<see cref="Welcome.WelcomeState"/>), handled as the Clone dialog's
    /// (<see cref="FinishClone"/>): the clone opens in that tab (<see cref="OpenFromWelcome"/>). <paramref name="tabId"/>
    /// null: the tab closed or took another repo meanwhile, so nothing opens (as the Mac's cancel()) and only a failure
    /// or a folder left behind shows. Nothing once the window closed. UI thread.
    /// </summary>
    internal void FinishWelcomeClone(MainWindow window, Guid? tabId, CloneOutcome outcome)
    {
        if (_quitting || !_windows.Contains(window))
            return;
        if (tabId is not { } id)
        {
            if (outcome is not CloneOutcome.Cloned)
                FinishClone(window, outcome, _ => { });
            return;
        }

        FinishClone(window, outcome, folder => OpenFromWelcome(window, id, folder));
    }

    /// <summary>
    /// Opens <paramref name="path"/> from the Welcome tab <paramref name="id"/> (a clone or an Init it ran; the Mac's
    /// open(_:fromWelcome:), WindowModel.swift 491-502 at dc864cb): while that tab is selected, as
    /// <see cref="OpenRepo"/> (it fills it); a clone that ended after the user switched away fills that tab without
    /// selecting it (<see cref="WindowTabs.Locate"/>, then the recent repos), unless the tab is gone or has a repo now,
    /// or the window already has the repo as a tab or in its archive (then nothing opens). UI thread.
    /// </summary>
    internal void OpenFromWelcome(MainWindow window, Guid id, string path)
    {
        if (_quitting || !_windows.Contains(window))
            return;
        if (window.Tabs.SelectedTabId == id)
        {
            OpenRepo(window, path);
            return;
        }

        if (window.Tabs.Tabs.FirstOrDefault(tab => tab.Id == id) is not { Path: null } || window.Tabs.HasRepo(path))
            return;
        bool located = false;
        window.Apply(model => located = model.Locate(id, path));
        if (located)
            _ = AddRecentAsync(path);
    }

    /// <summary>
    /// A Welcome tab's Init (WelcomeView.initRepository at dc864cb): <c>git init</c> in <paramref name="folder"/>
    /// (<see cref="GitOperations.InitRepositoryAsync"/>: made when missing, its files kept) with git of the gitPath
    /// preference in the write environment of no profile, off the UI thread (the preference read there too). Throws
    /// what it throws: <see cref="IOException"/> for a refused folder (its message names the path, raw),
    /// <see cref="GitError"/>, <see cref="GitExecutableError"/>.
    /// </summary>
    internal Task InitRepositoryAsync(string folder) => Task.Run(async () =>
    {
        (GitRunner runner, Dictionary<string, string> @base) = await AppGitAsync(CancellationToken.None)
            .ConfigureAwait(false);
        await GitOperations.InitRepositoryAsync(
            folder, runner, GitInvocation.Environment(null, @base, GitInvocation.Access.Write)).ConfigureAwait(false);
    });

    /// <summary>Where the Clone dialog puts a clone at first (the Mac's cloneParent): the folder of the most recent
    /// repo, else the user's profile folder; a UNC or device folder is never proposed (the as-typed check would reach
    /// its host). Text only.</summary>
    private string DefaultCloneParent()
    {
        string? recent = RecentRepos.Paths.FirstOrDefault();
        string? parent = recent is null ? null : Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(recent));
        return parent is { Length: > 0 } && !PathFlavor.Host.IsUncOrDevice(parent)
            ? parent
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    /// <summary>
    /// What a clone from the Clone dialog runs as (WelcomeView.clone at 888c259, a typed URL): git of the gitPath
    /// preference (<see cref="GitWarmup.GitAsync"/>) with its base environment, in the app's job as the tabs' git; the
    /// default profile once the profiles are read (none when there is none or they cannot be read) and its account
    /// tokens from the credential store, so <see cref="GitInvocation.CloneEnvironmentAsync"/> attaches one only when
    /// the gate allows it. Off the UI thread.
    /// </summary>
    private async Task<CloneContext> CloneContextAsync(CancellationToken ct)
    {
        (GitRunner runner, Dictionary<string, string> @base) = await AppGitAsync(ct).ConfigureAwait(false);
        Profile? profile = (await ProfileLibrary.LoadedAsync().ConfigureAwait(false))?.DefaultProfile;
        ct.ThrowIfCancellationRequested();
        IReadOnlyList<GitCredential> credentials =
            await HostingTokens.CredentialsAsync(profile, ProfileLibrary.Credentials).ConfigureAwait(false);
        return new CloneContext(runner, profile, @base, credentials);
    }

    /// <summary>Git of the gitPath preference (<see cref="GitWarmup.GitAsync"/>), run in the app's job as the tabs' git,
    /// with its base environment: what a clone and an Init run. Off the UI thread.</summary>
    private async Task<(GitRunner Runner, Dictionary<string, string> Base)> AppGitAsync(CancellationToken ct)
    {
        GitExecutable git = await GitWarmup.GitAsync(Preferences.Get<string>(PrefKey.GitPath), ct).ConfigureAwait(false);
        Action<Process>? join = null;
        try
        {
            join = ChildProcessJob.Shared.Assign;
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception)
        {
            Trace.WriteLine($"Histq: the clone's or Init's git runs outside the app's job: {error.Message}");
        }

        return (new GitRunner(git.ExecutablePath, join), GitInvocation.BaseEnvironment(gitExecutable: git.ExecutablePath));
    }

    /// <summary>A toast of the clone in <paramref name="window"/> (QA builds: recorded for the Clone dialog
    /// probe).</summary>
    private void ShowCloneToast(MainWindow window, ToastKind kind, string title, string? detail, string? message)
    {
        window.ShowToast(kind, title, detail, message);
        QaCloneToast(window, kind, title, detail, message);
    }

    partial void QaCloneToast(MainWindow window, ToastKind kind, string title, string? detail, string? message);

    /// <summary>Puts <paramref name="path"/> first in the recent repos once <paramref name="opened"/> says
    /// <see cref="OpenRepo"/> opened it.</summary>
    private async Task AddRecentOnceOpenedAsync(Task<bool> opened, string path)
    {
        if (await opened)
            await AddRecentAsync(path);
    }

    /// <summary>A divider drag ended on <paramref name="widths"/>: kept for every repo layout at once (they are told
    /// through <see cref="PanelWidthsChanged"/>) and saved as the panelWidths preference on the write worker.</summary>
    public void SetPanelWidths(PanelWidths widths)
    {
        if (widths == _panelWidths)
            return;
        _panelWidths = widths;
        _ = SetPreference(PrefKey.PanelWidths, widths.Encoded);
        PanelWidthsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The preset, a side panel's toggle, Stacked's split, Columns' widths or every size (Reset Layout)
    /// changed: every repo layout of every window places its panels again (the kept ones too). UI thread, in the
    /// click's call.</summary>
    public event EventHandler? LayoutChanged;

    /// <summary>The repo layouts' preset (layoutPreset): read at launch, then what <see cref="SetLayoutPreset"/>
    /// chose.</summary>
    internal LayoutPreset CurrentLayoutPreset => _layoutPreset;

    /// <summary>The sidebar's toggle (showSidebar); Focus hides the sidebar whatever it says.</summary>
    internal bool ShowSidebar => _showSidebar;

    /// <summary>The detail's toggle (showDetail); Focus, and an open pull request outside Stacked, hide the detail
    /// whatever it says.</summary>
    internal bool ShowDetail => _showDetail;

    /// <summary>Stacked: the graph's share of panel 2's height above the bottom pane (stackedSplit).</summary>
    internal double StackedSplit => _stackedSplit;

    /// <summary>Columns' stored widths (columnsWidths), before they are fitted in a layout's width.</summary>
    internal ColumnsWidths ColumnsWidths => _columnsWidths;

    /// <summary>
    /// View › Classic / Stacked / Columns / Focus (HistqApp.swift chooseLayout, LayoutPreset.choose at d4ecc67): every
    /// window's repo layouts switch in this call (<see cref="LayoutChanged"/>); Focus while in Focus returns to the
    /// preset Focus left, which turning Focus on remembers. Both values are written on the write worker, and every
    /// window's minimum size follows (Columns' is wider, and grows a narrower window).
    /// </summary>
    internal void SetLayoutPreset(LayoutPreset preset)
    {
        (LayoutPreset next, LayoutPreset? remembered) = LayoutPreset.Chosen(_layoutPreset, _presetBeforeFocus, preset);
        if (remembered is { } before)
        {
            _presetBeforeFocus = before;
            _ = SetPreference(PrefKey.PresetBeforeFocus, before.RawValue);
        }

        if (next == _layoutPreset)
            return;
        _layoutPreset = next;
        LayoutChanged?.Invoke(this, EventArgs.Empty);
        foreach (MainWindow window in _windows.ToList())
            ApplyMinimumSize(window, grow: true);
        _ = SetPreference(PrefKey.LayoutPreset, next.RawValue);
    }

    /// <summary>View › Hide / Show Sidebar (HistqApp.swift toggleSidebarPanel): flips the toggle for every repo layout
    /// at once, then writes it.</summary>
    internal void ToggleSidebar()
    {
        _showSidebar = !_showSidebar;
        LayoutChanged?.Invoke(this, EventArgs.Empty);
        _ = SetPreference(PrefKey.ShowSidebar, _showSidebar);
    }

    /// <summary>View › Hide / Show Detail (HistqApp.swift toggleDetailPanel): flips the toggle for every repo layout at
    /// once, then writes it.</summary>
    internal void ToggleDetail()
    {
        _showDetail = !_showDetail;
        LayoutChanged?.Invoke(this, EventArgs.Empty);
        _ = SetPreference(PrefKey.ShowDetail, _showDetail);
    }

    /// <summary>
    /// View › Reset Layout (LayoutPreset.reset): the panel widths (Columns' too), Stacked's split and both side panels'
    /// toggles go back to their defaults for every repo layout at once; then each key of
    /// <see cref="LayoutPresets.ResetKeys"/> is written with its default (Preferences has no remove; historyPanelWidth
    /// has no reader on Windows, whose file history stays in panel 2). The preset stays, and so does the one Focus
    /// returns to.
    /// </summary>
    internal void ResetLayout()
    {
        _panelWidths = RepoLayoutMetrics.Defaults;
        _columnsWidths = ColumnsWidths.Decode(null);
        _stackedSplit = (double)PrefKey.StackedSplit.Default;
        _showSidebar = (bool)PrefKey.ShowSidebar.Default;
        _showDetail = (bool)PrefKey.ShowDetail.Default;
        PanelWidthsChanged?.Invoke(this, EventArgs.Empty);
        LayoutChanged?.Invoke(this, EventArgs.Empty);
        foreach (PrefKey key in LayoutPreset.ResetKeys)
            _ = SetPreference(key, key.Default);
    }

    /// <summary>Appearance › Code font size's sizes (AppearanceSettings.codeFontSizes at d4ecc67).</summary>
    private static readonly double[] CodeFontSizes = [11, 12, 13, 14, 16];

    /// <summary>
    /// View › Zoom In / Zoom Out / Actual Size (<paramref name="step"/> 1, -1, 0; ported from HistqApp.swift
    /// zoomCodeFont and zoomedCodeFontSize at d4ecc67): the code font size becomes the next listed size up or down, or
    /// 12; nothing at either end of the list or at 12 already. Read and written on the write worker, after the writes
    /// queued before it, so a key never waits on the preferences' lock.
    /// </summary>
    internal Task ZoomCodeFont(int step) => Persist(() =>
    {
        double current = Preferences.Get<double>(PrefKey.CodeFontSize);
        double? size = step switch
        {
            > 0 => CodeFontSizes.Where(listed => listed > current).Select(listed => (double?)listed).FirstOrDefault(),
            < 0 => CodeFontSizes.Where(listed => listed < current).Select(listed => (double?)listed).LastOrDefault(),
            _ => current == 12 ? null : 12,
        };
        if (size is not { } next)
            return;
        Preferences.Set(PrefKey.CodeFontSize, next);
        RaisePreferenceChanged(PrefKey.CodeFontSize);
    }, PrefKey.CodeFontSize.Name);

    /// <summary>Stacked: the split divider's drag ended on <paramref name="split"/> (the graph's share of panel 2):
    /// kept for every repo layout at once, then written (stackedSplit).</summary>
    internal void SetStackedSplit(double split)
    {
        if (split == _stackedSplit)
            return;
        _stackedSplit = split;
        _ = SetPreference(PrefKey.StackedSplit, split);
        LayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Columns: a divider's drag ended on <paramref name="widths"/>: kept for every repo layout at once, then
    /// written (columnsWidths), never into panelWidths.</summary>
    internal void SetColumnsWidths(ColumnsWidths widths)
    {
        if (widths == _columnsWidths)
            return;
        _columnsWidths = widths;
        _ = SetPreference(PrefKey.ColumnsWidths, widths.Encoded);
        LayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Sets <paramref name="window"/>'s minimum size to <see cref="LayoutPresets.MinimumWindowSize"/> for its tab
    /// position and the preset (HistqApp.swift WindowSizing.clampMinimum at d4ecc67): the client area's minimum in
    /// physical pixels (epx times the window's DPI scale) plus the frame around it (the presenter's minimum is the
    /// outer size), at most the display's work area. <paramref name="grow"/> (a preset or tab position change, a new
    /// window): a smaller window grows to it, its top-left kept inside the work area. Only for a restored window (a
    /// maximized or minimized one has another frame); its next size change (a restore, a DPI change) sets it again.
    /// </summary>
    private void ApplyMinimumSize(MainWindow window, bool grow)
    {
        AppWindow app = window.AppWindow;
        if (app.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Restored } presenter)
            return;
        double scale = GetDpiForWindow(WindowNative.GetWindowHandle(window)) / 96.0;
        if (!(scale > 0))
            return;
        (double width, double height) = LayoutPreset.MinimumWindowSize(
            window.TabPosition == TabPosition.Left, _layoutPreset);
        SizeInt32 size = app.Size;
        SizeInt32 client = app.ClientSize;
        RectInt32 work = DisplayArea.GetFromWindowId(app.Id, DisplayAreaFallback.Nearest).WorkArea;
        int minWidth = Math.Min((int)Math.Ceiling(width * scale) + size.Width - client.Width, work.Width);
        int minHeight = Math.Min((int)Math.Ceiling(height * scale) + size.Height - client.Height, work.Height);
        if (presenter.PreferredMinimumWidth != minWidth)
            presenter.PreferredMinimumWidth = minWidth;
        if (presenter.PreferredMinimumHeight != minHeight)
            presenter.PreferredMinimumHeight = minHeight;
        if (!grow || (size.Width >= minWidth && size.Height >= minHeight))
            return;
        int grownWidth = Math.Max(size.Width, minWidth);
        int grownHeight = Math.Max(size.Height, minHeight);
        PointInt32 at = app.Position;
        int x = Math.Max(work.X, Math.Min(at.X, work.X + work.Width - grownWidth));
        int y = Math.Max(work.Y, Math.Min(at.Y, work.Y + work.Height - grownHeight));
        app.MoveAndResize(new RectInt32(x, y, grownWidth, grownHeight));
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);

    /// <summary>Row Height ▾: the graphs' row density ("compact", "regular", "comfortable"), for every graph at once,
    /// and saved (rowDensity).</summary>
    internal void SetRowDensity(string density)
    {
        if (string.Equals(density, GraphLook.RowDensity, StringComparison.Ordinal))
            return;
        GraphLook = GraphLook with { RowDensity = density };
        _ = SetPreference(PrefKey.RowDensity, density);
        GraphLookChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Settings › Appearance's Date format: <paramref name="format"/> (dateFormat), saved. The graphs, panels and
    /// dialogs made from then on show it, and so does every open graph (<see cref="GraphLookChanged"/>).</summary>
    internal void SetDateFormat(string format)
    {
        if (string.Equals(format, GraphLook.DateFormat, StringComparison.Ordinal))
            return;
        GraphLook = GraphLook with { DateFormat = format };
        _ = SetPreference(PrefKey.DateFormat, format);
        GraphLookChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Settings › Appearance's Lane colors: <paramref name="colors"/> (laneColors' "vivid" or "gradient") for
    /// every graph, and saved; the graphs draw with its palette at once, and every open tab reads its log again to color
    /// its lanes by it (<see cref="GraphLookChanged"/>).</summary>
    internal void SetLaneColors(string colors)
    {
        bool gradient = RepoLoader.ColoringFrom(colors) == GraphLayout.Coloring.Column;
        if (gradient == GraphLook.Gradient)
            return;
        GraphLook = GraphLook with { Gradient = gradient };
        _ = SetPreference(PrefKey.LaneColors, colors);
        GraphLookChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Settings › Appearance's Fade other worktrees (graphFadeOtherWorktrees), saved; every open tab reads its
    /// log again to fade by it (<see cref="GraphLookChanged"/>).</summary>
    internal void SetFadeOtherWorktrees(bool fade)
    {
        if (fade == GraphLook.FadeOtherWorktrees)
            return;
        GraphLook = GraphLook with { FadeOtherWorktrees = fade };
        _ = SetPreference(PrefKey.GraphFadeOtherWorktrees, fade);
        GraphLookChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Settings › General's Commit avatars: <paramref name="mode"/> (avatarMode's "generated", "real",
    /// "initials" or "colored") for every graph at once, and saved; every graph draws its avatars again
    /// (<see cref="GraphLookChanged"/>).</summary>
    internal void SetAvatarMode(string mode)
    {
        if (string.Equals(mode, GraphLook.AvatarMode, StringComparison.Ordinal))
            return;
        GraphLook = GraphLook with { AvatarMode = mode };
        _ = SetPreference(PrefKey.AvatarMode, mode);
        GraphLookChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Settings › Appearance › Sidebar: the sections' order and hidden ids as the two preferences keep them
    /// (sidebarSectionOrder, hiddenSidebarSections); every sidebar follows at once, and a preference is written only
    /// when it changed. UI thread.</summary>
    internal void SetSidebarSections(string order, string hidden)
    {
        var next = new SidebarSections(order, hidden);
        SidebarSections before = SidebarSections;
        bool orderChanged = !string.Equals(next.OrderText, before.OrderText, StringComparison.Ordinal);
        bool hiddenChanged = !string.Equals(next.HiddenText, before.HiddenText, StringComparison.Ordinal);
        if (!orderChanged && !hiddenChanged)
            return;
        SidebarSections = next;
        if (orderChanged)
            _ = SetPreference(PrefKey.SidebarSectionOrder, next.OrderText);
        if (hiddenChanged)
            _ = SetPreference(PrefKey.HiddenSidebarSections, next.HiddenText);
        SidebarSectionsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Set Author Emoji… / Remove Author Emoji: <paramref name="emoji"/> (null removes it) as the avatar of the
    /// author <paramref name="identity"/> (<see cref="AvatarRenderer.Identity"/>) in every graph, saved app-wide
    /// (authorEmojis). Removing one always works; setting one is refused past the caps
    /// (<see cref="AuthorEmojiDialog.CanSave"/>).</summary>
    internal void SetAuthorEmoji(string identity, string? emoji)
    {
        if (emoji is not null && !AuthorEmojiDialog.CanSave(GraphLook.AuthorEmojis, identity))
        {
            Trace.WriteLine("Histq: author emoji not saved (too many, or the author's identity is too long)");
            return;
        }

        var emojis = new Dictionary<string, string>(GraphLook.AuthorEmojis, StringComparer.Ordinal);
        bool changed = emoji is null ? emojis.Remove(identity)
            : !(emojis.TryGetValue(identity, out string? old) && string.Equals(old, emoji, StringComparison.Ordinal));
        if (!changed)
            return;
        if (emoji is not null)
            emojis[identity] = emoji;
        GraphLook = GraphLook with { AuthorEmojis = emojis };
        _ = SetPreference(PrefKey.AuthorEmojis, emojis);
        GraphLookChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Saves a repo tab's graph view (hidden, soloed, pinned branches, hide stale) as on the Mac (RepoSession.saveView):
    /// a workspace window's into its workspace (written with the session), else the folder's own file
    /// (<see cref="RepoViewState.FileFor"/>), on the preference writes' worker, which a quit waits for.
    /// </summary>
    internal void SaveRepoView(MainWindow window, string repoPath, RepoViewState view)
    {
        if (OpenWorkspaceOf(window) is { } workspace)
        {
            if (workspace.SetView(view, repoPath))
                _store.Schedule();
            return;
        }

        string root = ((App)Application.Current).StatePaths.Root;
        _ = Persist(() => view.Save(RepoViewState.FileFor(root, repoPath)), "repo view");
    }

    /// <summary>A workspace window's stored view of <paramref name="repoPath"/>; null in an Untitled window or for a
    /// repo new to the workspace (its tab then starts from the folder's own file).</summary>
    internal RepoViewState? WorkspaceView(MainWindow window, string repoPath) =>
        OpenWorkspaceOf(window)?.View(repoPath);

    /// <summary>A workspace window's repo with no stored view yet: the view its tab started from is recorded, as on the
    /// Mac, so its file keeps it.</summary>
    internal void RecordWorkspaceView(MainWindow window, string repoPath, RepoViewState view)
    {
        if (OpenWorkspaceOf(window) is { } workspace && workspace.View(repoPath) is null && workspace.SetView(view, repoPath))
            _store.Schedule();
    }

    /// <summary>A graph's column drag ended, or a column was shown or hidden: kept for every graph at once (they are
    /// told through <see cref="GraphColumnsChanged"/>) and the preferences that changed saved on the write worker.</summary>
    internal void SetGraphColumns(GraphColumnSettings settings)
    {
        GraphColumnSettings old = _graphColumns;
        if (settings == old)
            return;
        _graphColumns = settings;
        if (!string.Equals(settings.EncodedWidths, old.EncodedWidths, StringComparison.Ordinal))
            _ = SetPreference(PrefKey.GraphColumnWidths, settings.EncodedWidths);
        if (settings.ShowMessage != old.ShowMessage)
            _ = SetPreference(PrefKey.GraphShowMessage, settings.ShowMessage);
        if (settings.ShowAuthor != old.ShowAuthor)
            _ = SetPreference(PrefKey.GraphShowAuthor, settings.ShowAuthor);
        if (settings.ShowDate != old.ShowDate)
            _ = SetPreference(PrefKey.GraphShowDate, settings.ShowDate);
        GraphColumnsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// "Repo not found"'s Locate: a folder picker owned by <paramref name="window"/>; the folder picked then shows in the
    /// tab <paramref name="id"/> (<see cref="WindowTabs.Locate"/>) and, when the tab took it, joins the recent repos. The
    /// picker cannot start at the nearest folder that still exists, as the Mac's does (the system picker takes no start
    /// folder), and nothing about the old path is probed.
    /// </summary>
    public void LocateRepo(MainWindow window, Guid id) => _ = LocateRepoAsync(window, id);

    /// <summary>
    /// The folders and workspace files of the launch (positional arguments, and a QA build's <c>-HistqOpen</c>), once
    /// <paramref name="restored"/> (the session's windows are open): each is checked off the UI thread, a
    /// <c>.histqws</c> file opens as a workspace (Open Workspace…), a folder as a tab of the front window
    /// (<see cref="OpenRepo"/>: the selected Welcome tab filled, else a new tab), as the Mac's application(_:open:)
    /// does; anything else is skipped. Never faults.
    /// </summary>
    public async Task OpenAtLaunchAsync(Task restored, Task<IReadOnlyList<(string Path, bool IsWorkspace)>> entries)
    {
        try
        {
            // Both are usually done by now (the entries were checked while XAML started): the folders then open in this
            // call, before the window's first frame, and a repo tab's load starts at once. Else the awaits resume on the
            // UI thread (its SynchronizationContext).
            await restored;
            IReadOnlyList<(string Path, bool IsWorkspace)> found = await entries;
            foreach ((string path, bool isWorkspace) in found)
            {
                if (_quitting)
                    return;
                if (isWorkspace)
                    OpenWorkspace(path, null);
                else if (_windows.Count > 0)
                    OpenRepo(_windows[0], path);
            }
        }
        catch (Exception error)
        {
            CrashLog.Recovered("OpenAtLaunch (launch folders not opened)", error);
        }
        finally
        {
            // A launch folder's session its tab did not take (not opened, or opened in a workspace window with its own
            // view of the repo) stops.
            GitWarmup.ReleaseLaunchSessions();
        }
    }

    /// <summary>Saves <paramref name="value"/> as <paramref name="key"/> on the write worker, then raises
    /// <see cref="PreferenceChanged"/> there; the task ends once it is written (after every write queued before
    /// it).</summary>
    public Task SetPreference<T>(PrefKey key, T value) => Persist(() =>
    {
        Preferences.Set(key, value);
        RaisePreferenceChanged(key);
    }, key.Name);

    /// <summary>
    /// A preference was written through <see cref="SetPreference"/> (raised for every key, after the write, on the
    /// write worker, never on a UI thread): its key. Static, since the repo sessions follow it from the moment they start,
    /// a launch folder's before any window exists (each one subscribes in <c>Start</c> and unsubscribes in
    /// <c>Dispose</c>). A handler reads the new value from <see cref="Preferences"/>; it must be quick (the writes queued
    /// after it wait) and marshal what it does on a UI thread itself.
    /// </summary>
    internal static event Action<PrefKey>? PreferenceChanged;

    /// <summary>Tells <see cref="PreferenceChanged"/>; a handler's failure is logged, never reported as the write's.</summary>
    private static void RaisePreferenceChanged(PrefKey key)
    {
        try
        {
            PreferenceChanged?.Invoke(key);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("WindowManager.PreferenceChanged", error);
        }
    }

    /// <summary>Where every window's tabs show: the preference (in a QA build, the <c>-HistqTabPosition</c> flag over it)
    /// as first read, then what View › Move Tabs to the Left / Top chose (the flag counts at startup only). New windows
    /// open with it.</summary>
    internal TabPosition CurrentTabPosition => _tabPosition ??= TabPositions.Current(Preferences);

    /// <summary>
    /// View › Move Tabs to the Left / Top (HistqApp.swift toggleTabPosition): every open window swaps between the
    /// title bar's strip and the vertical panel at once, keeping its selection; the tabPosition preference is written on
    /// the write worker.
    /// </summary>
    internal void SetTabPosition(TabPosition position)
    {
        if (position == CurrentTabPosition)
            return;
        _tabPosition = position;
        _ = SetPreference(PrefKey.TabPosition, position == TabPosition.Left ? "left" : "top");
        foreach (MainWindow window in _windows.ToList())
        {
            window.SetTabPosition(position);
            ApplyMinimumSize(window, grow: true);
        }
    }

    /// <summary>
    /// Choose git…: a file picker for git.exe owned by <paramref name="window"/>. The picked file's path; null when the
    /// user cancels, another picker is open, or the window closed meanwhile.
    /// </summary>
    public async Task<string?> PickGitAsync(MainWindow window)
    {
        if (_picking)
            return null;
        _picking = true;
        string? path;
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
            picker.FileTypeFilter.Add(".exe");
            // An unpackaged app's picker needs its owner window.
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(window));
            StorageFile? file = await picker.PickSingleFileAsync();
            path = file?.Path;
        }
        catch (Exception error)
        {
            Trace.WriteLine($"Histq: git picker failed: {error.Message}");
            return null;
        }
        finally
        {
            _picking = false;
        }

        return string.IsNullOrEmpty(path) || _quitting || !_windows.Contains(window) ? null : path;
    }

    // Closing tabs.

    /// <summary>
    /// The one way tabs close (the Mac's askBeforeClosing on a tab close): each of <paramref name="ids"/>, in tab order,
    /// whose mounted repo layout has unsaved editor text (or a save running) is selected and asks through its leave
    /// guard (<see cref="RepoTabSession.ConfirmLeaveEditorAsync"/>), again when text was typed during its Save; a
    /// Cancel, a refused or failed save, or a save already running keeps every tab. Then <paramref name="apply"/> runs
    /// once. With no unsaved text it runs in this call, as before, even while a close of this window is asking. True
    /// when it ran; false when kept, or dropped while a close of this window is asking. UI thread.
    /// </summary>
    internal Task<bool> TryCloseTabsAsync(MainWindow window, IReadOnlyCollection<Guid> ids, Action<WindowTabs> apply)
    {
        if (Asking(window, ids).Count == 0)
        {
            window.Apply(apply);
            return Task.FromResult(true);
        }

        if (_askingToClose.Contains(window))
            return Task.FromResult(false);
        return AskThenAsync(window, ids, () => window.Apply(apply));
    }

    /// <summary>A close that can leave no tab (Close Tab, Ctrl+W, Close Tabs): through <see cref="TryCloseTabsAsync"/>;
    /// the window closes (<see cref="TryCloseWindowAsync"/>) when <paramref name="close"/> says no tab is left. UI
    /// thread. With nothing to ask it all runs in this call, so an exception reaches the caller as before; after a
    /// prompt it is logged (<see cref="CrashLog.Recovered"/>).</summary>
    internal Task CloseTabsAsync(MainWindow window, IReadOnlyCollection<Guid> ids, Func<WindowTabs, bool> close)
    {
        bool keep = true;
        Task<bool> closed = TryCloseTabsAsync(window, ids, model => keep = close(model));
        if (!closed.IsCompleted)
            return ThenCloseWindowAsync(closed);
        return closed.Result && !keep ? TryCloseWindowAsync(window) : Task.CompletedTask;

        async Task ThenCloseWindowAsync(Task<bool> asked)
        {
            try
            {
                if (await asked && !keep)
                    await TryCloseWindowAsync(window);
            }
            catch (Exception error)
            {
                // Not awaited by its callers: an exception here would go unobserved.
                CrashLog.Recovered("Close Tab", error);
            }
        }
    }

    /// <summary>
    /// The one way a window closes from code (Ctrl+Shift+W, Close Window, its last tab closed) or by its title-bar
    /// close and Alt+F4 (<see cref="MainWindow"/>'s AppWindow.Closing, the Mac's windowShouldClose): the window comes
    /// forward and each of its tabs with unsaved editor text asks in turn, as <see cref="TryCloseTabsAsync"/> does; a
    /// Cancel keeps the window. Then it closes (<see cref="MainWindow.CloseConfirmed"/>), and <see cref="OnClosed"/>
    /// runs as before. With no unsaved text it closes in this call, unless the onboarding runs over it: that ends first
    /// and the close waits for its demo's removal (<see cref="CloseNow"/>). True when it closed (under the onboarding:
    /// once the prompts passed). UI thread.
    /// </summary>
    internal Task<bool> TryCloseWindowAsync(MainWindow window)
    {
        if (_askingToClose.Contains(window) || !_windows.Contains(window))
            return Task.FromResult(false);
        if (Asking(window, null).Count == 0)
            return CloseNow(window);

        Show(window);
        // A Cancel keeps the onboarding running too: it ends only once the window closes.
        return AskThenAsync(window, null, () => _ = CloseNow(window));
    }

    /// <summary>
    /// Closes <paramref name="window"/>, nothing left to ask: in this call (<see cref="MainWindow.CloseConfirmed"/>),
    /// or under the onboarding once it ended (not done) and its demo is removed, waited for at most
    /// <see cref="DemoRemovalTimeout"/> with the window hidden (the Mac's windowWillClose ends it,
    /// HistqApp.swift 1064-1066 at dc864cb; on Windows the last window's close ends the process, so the removal goes
    /// first; one cut short is left to the next launch's sweep). True when it closed. Without the onboarding an
    /// exception reaches the caller in this call, as before; the onboarding's way never faults. UI thread.
    /// </summary>
    private Task<bool> CloseNow(MainWindow window)
    {
        if (!Accelerators.IsOnboarding(window))
        {
            window.CloseConfirmed();
            return Task.FromResult(true);
        }

        return EndOnboardingThenCloseAsync();

        async Task<bool> EndOnboardingThenCloseAsync()
        {
            await EndOnboardingForCloseAsync(window, hide: true);
            // Never inside the AppWindow.Closing call that was cancelled for this (a card step has no demo to wait
            // for): the close runs on the next turn.
            await Task.Yield();
            // Closed meanwhile (Exit from another window): OnClosed ran.
            if (!_windows.Contains(window))
                return false;
            try
            {
                window.CloseConfirmed();
                return true;
            }
            catch (Exception error)
            {
                // Not awaited by every caller. The window stays open, shown again: its next close asks again.
                CrashLog.Recovered("Close (onboarding ended)", error);
                window.AppWindow.Show();
                return false;
            }
        }
    }

    /// <summary>A tab of <paramref name="window"/> has unsaved editor text (or a save running): its close asks first
    /// (<see cref="TryCloseWindowAsync"/>). UI thread.</summary>
    internal bool AsksBeforeClosing(MainWindow window) => Asking(window, null).Count > 0;

    /// <summary>The tabs of <paramref name="window"/> among <paramref name="ids"/> (null: all), in tab order, whose
    /// mounted repo layout has unsaved editor text or a save running, or unsaved conflict choices (text typed in the
    /// conflict editor's open Output box applied first, <see cref="FlushConflictEdits"/>).</summary>
    private static List<Guid> Asking(MainWindow window, IReadOnlyCollection<Guid>? ids)
    {
        List<Guid> candidates = [.. window.Tabs.Tabs.Select(tab => tab.Id).Where(id => ids is null || ids.Contains(id))];
        foreach (Guid id in candidates)
            FlushConflictEdits(window, id);
        return [.. candidates.Where(id => window.SessionOf(id) is { LeaveAsks: true })];
    }

    /// <summary>The conflict editor's open Output box of tab <paramref name="id"/>'s mounted layout applied to its merge
    /// (in memory only), so a close counts its typed text as unsaved choices. Never in <c>LeaveAsks</c> itself: the tab
    /// host reads that on every sync. UI thread.</summary>
    private static void FlushConflictEdits(MainWindow window, Guid id) =>
        window.SessionOf(id)?.FlushConflictEdits?.Invoke();

    /// <summary>While a tab of <paramref name="ids"/> (null: the whole window) has unsaved editor text, the first one
    /// asks (its tab selected, so its prompt names its file); the set is read again after each answer, since the window
    /// takes input while a Save runs. Then <paramref name="then"/> runs when none cancelled and the window is still
    /// open. Another close of the window is dropped meanwhile (<see cref="_askingToClose"/>). Never faults. UI
    /// thread.</summary>
    private async Task<bool> AskThenAsync(MainWindow window, IReadOnlyCollection<Guid>? ids, Action then)
    {
        _askingToClose.Add(window);
        try
        {
            while (_windows.Contains(window) && Asking(window, ids) is [var id, ..])
            {
                // The tab shows while its prompt names its file.
                if (window.Tabs.SelectedTabId != id)
                    window.Apply(model => model.SelectTab(id));
                while (window.SessionOf(id) is { LeaveAsks: true } session)
                {
                    if (!await session.ConfirmLeaveEditorAsync())
                        return false;
                }
            }

            if (!_windows.Contains(window))
                return false;
            then();
            return true;
        }
        catch (Exception error)
        {
            // Not awaited by every caller: an exception here would go unobserved.
            CrashLog.Recovered("Close (kept)", error);
            return false;
        }
        finally
        {
            _askingToClose.Remove(window);
        }
    }

    /// <summary>
    /// File › Exit and Close Workspace ask first (the Mac's applicationShouldTerminate): while one of
    /// <paramref name="windows"/> (re-read after each prompt, so a window opened or text typed meanwhile asks too) has
    /// unsaved editor text, that window comes forward and asks (<see cref="AskThenAsync"/>); a Cancel, or a close of it
    /// already asking, stops. True when none is left with unsaved text: the caller goes on with no await in between.
    /// Never faults. UI thread.
    /// </summary>
    private async Task<bool> AskEveryWindowAsync(Func<IEnumerable<MainWindow>> windows)
    {
        while (windows().FirstOrDefault(AsksBeforeClosing) is { } window)
        {
            if (_askingToClose.Contains(window))
                return false;
            Show(window);
            if (!await AskThenAsync(window, null, () => { }) && _windows.Contains(window))
                return false;
        }

        return true;
    }

    // Popping an archived tab out.

    /// <summary>The archive's row <paramref name="index"/> pops out (<see cref="WindowTabs.OpenArchived"/>: the Archive
    /// flyout, All Tabs' archived rows), through
    /// <see cref="TryOpenArchivedAsync(MainWindow, Func{WindowTabs, bool}, Action{WindowTabs})"/>. UI thread.</summary>
    internal Task<bool> TryOpenArchivedAsync(MainWindow window, int index)
    {
        // The row's entry, not its index: an archive change while a prompt is up (a tab archived meanwhile) shifts the
        // rows, so the entry clicked is looked up again when it pops out; gone by then, nothing pops out.
        IReadOnlyList<SavedTab> archived = window.Tabs.ArchivedTabs;
        SavedTab? entry = index >= 0 && index < archived.Count ? archived[index] : null;
        return TryOpenArchivedAsync(window, _ => true, model =>
        {
            for (int at = 0; entry is not null && at < model.ArchivedTabs.Count; at++)
            {
                if (ReferenceEquals(model.ArchivedTabs[at], entry))
                {
                    model.OpenArchived(at);
                    return;
                }
            }
        });
    }

    /// <summary>
    /// The one way a change that can pop an archived tab out runs (<see cref="WindowTabs.OpenArchived"/> stows the tab
    /// popped out before, which unmounts its layout): when <paramref name="stows"/> says it pops one out and the
    /// popped-out tab has unsaved editor text, that tab asks first (<see cref="TryCloseTabsAsync"/>); a Cancel keeps it
    /// all. Then <paramref name="apply"/> runs; with nothing to ask, in this call, as before. True when it ran. UI
    /// thread.
    /// </summary>
    internal Task<bool> TryOpenArchivedAsync(
        MainWindow window, Func<WindowTabs, bool> stows, Action<WindowTabs> apply) =>
        TryCloseTabsAsync(window, window.Tabs.ArchivedOut is { } shown && stows(window.Tabs) ? [shown.Id] : [], apply);

    /// <summary>The popped-out archived tab has unsaved editor text: popping another out asks first (a flyout row then
    /// acts once it has closed). UI thread.</summary>
    internal bool ArchivedOutAsks(MainWindow window)
    {
        if (window.Tabs.ArchivedOut is not { } shown)
            return false;
        FlushConflictEdits(window, shown.Id);
        return window.SessionOf(shown.Id) is { LeaveAsks: true };
    }

    // Worktrees (ported from WindowModel.swift at 888c259: wire's openInTab and asksBeforeRemovingWorktree, 595-615;
    // closeRemovedWorktreeTabs, 1136-1156).

    /// <summary>The window and the tab whose mounted repo layout runs <paramref name="session"/>; null when none does (its
    /// tab closed). UI thread.</summary>
    internal (MainWindow Window, Guid Id)? TabOf(RepoTabSession session)
    {
        foreach (MainWindow window in _windows)
        {
            foreach (WindowTabs.Tab tab in window.Tabs.Tabs)
            {
                if (ReferenceEquals(window.SessionOf(tab.Id), session))
                    return (window, tab.Id);
            }
        }

        return null;
    }

    /// <summary>
    /// A worktree's Open in New Tab (another worktree of <paramref name="session"/>'s repo): it opens in that tab's
    /// window beside the tab's group and is selected at once (<see cref="WindowTabs.OpenTab"/> with the tab as the
    /// opener; its tab when one has it, its archive entry popped out, asking first about the popped-out tab's unsaved
    /// text), then goes first in the recent repos, as <see cref="OpenRepo"/>. A new tab made beside the opener starts
    /// with the opener's profile once that one is resolved, unless the worktree remembers its own
    /// (<see cref="RepoTabSession.InheritProfile"/>; WindowModel.openTab(_:opener:) 450-456 at ee39bcc). UI thread.
    /// </summary>
    internal void OpenWorktree(RepoTabSession session, string path)
    {
        if (TabOf(session) is not { } found)
            return;
        (MainWindow window, Guid id) = found;
        (Guid Id, Guid? Profile)? inherits = null;
        Guid? shown = null;
        Task<bool> opened = TryOpenArchivedAsync(window, model => model.OpensArchived(path), model =>
        {
            HashSet<Guid> before = [.. model.Tabs.Select(tab => tab.Id)];
            bool opener = before.Contains(id);
            Dictionary<Guid, string?> paths = model.Tabs.ToDictionary(tab => tab.Id, tab => tab.Path);
            model.OpenTab(path, opener: id);
            shown = NewlyOpened(model, paths);
            // Only the opener's new tab (the Mac's opener branch): not a tab that had the folder, a filled Welcome tab
            // or an archived tab popped out (it keeps its own profile).
            if (opener && session.ProfileResolved.IsCompleted && model.SelectedTabId is { } selected
                && !before.Contains(selected)
                && model.Tabs.FirstOrDefault(tab => tab.Id == selected) is { Archived: false })
            {
                inherits = (selected, session.ProfileId);
            }
        });
        _ = InheritProfileOnceOpenedAsync(window, opened, () => inherits);
        _ = ShowTerminalOnceOpenedAsync(window, opened, () => shown);
        _ = AddRecentOnceOpenedAsync(opened, path);
    }

    /// <summary>Once <paramref name="opened"/> ran, the new tab's session (mounted by the open) takes the opener's
    /// profile; a choice swapped in at once is saved on the tab. UI thread.</summary>
    private static async Task InheritProfileOnceOpenedAsync(
        MainWindow window, Task<bool> opened, Func<(Guid Id, Guid? Profile)?> inherits)
    {
        try
        {
            if (!await opened || inherits() is not { } tab || window.SessionOf(tab.Id) is not { } session)
                return;
            if (session.InheritProfile(tab.Profile) is { } choice)
                window.Apply(model => model.SetProfile(tab.Id, choice));
        }
        catch (Exception error)
        {
            CrashLog.Recovered("OpenWorktree profile (not inherited)", error);
        }
    }

    /// <summary>
    /// Removes the worktree <paramref name="path"/> from <paramref name="session"/>'s tab: first each tab of that
    /// worktree with unsaved editor text, in every window, asks (its tab selected; the Mac's asksBeforeRemovingWorktree)
    /// and a Cancel keeps the worktree (<see cref="RepoTabSession.RemoveWorktreeOutcome.Failed"/>); then the write
    /// (<see cref="RepoTabSession.RemoveWorktreeAsync"/>); once it went through, its tabs close
    /// (<see cref="CloseRemovedWorktree"/>). UI thread; returns there.
    /// </summary>
    internal async Task<RepoTabSession.RemoveWorktreeOutcome> RemoveWorktreeAsync(
        RepoTabSession session, string path, bool force)
    {
        if (!await AskBeforeRemovingWorktreeAsync(path))
            return RepoTabSession.RemoveWorktreeOutcome.Failed;
        RepoTabSession.RemoveWorktreeOutcome outcome = await session.RemoveWorktreeAsync(path, force);
        if (outcome == RepoTabSession.RemoveWorktreeOutcome.Removed)
            CloseRemovedWorktree(path);
        return outcome;
    }

    /// <summary>
    /// "Merge … into &lt;branch&gt;" or "Fast-forward &lt;branch&gt; to …" run inside the other worktree
    /// <paramref name="path"/> from <paramref name="session"/>'s tab (<see cref="RepoTabSession.MergeInWorktreeAsync"/>,
    /// whose arguments these are). Its window side (RepoSession.run 6625-6650 and WindowModel.swift 607-610 at 888c259):
    /// once it went through, or stopped on conflicts, each open tab of that worktree, in every window, reads its refs
    /// again (<see cref="RefreshWorktreeTabs"/>: its Undo then names the merge); a stop on conflicts also opens or selects
    /// that worktree's tab beside <paramref name="session"/>'s (<see cref="OpenWorktree"/>). UI thread; returns there.
    /// </summary>
    internal async Task<RepoTabSession.MergeInWorktreeOutcome> MergeInWorktreeAsync(
        RepoTabSession session, string path, string branch, string revision, GitOperations.MergeMode? mode,
        string title)
    {
        RepoTabSession.MergeInWorktreeOutcome outcome =
            await session.MergeInWorktreeAsync(path, branch, revision, mode, title);
        if (outcome == RepoTabSession.MergeInWorktreeOutcome.Failed)
            return outcome;
        RefreshWorktreeTabs(path);
        if (outcome == RepoTabSession.MergeInWorktreeOutcome.Conflicts)
            OpenWorktree(session, path);
        return outcome;
    }

    /// <summary>A write ran inside the worktree <paramref name="path"/> from another worktree's tab: each mounted tab of
    /// it, in every window, reads its refs and status again (<see cref="RepoTabSession.RefreshRefs"/>; its Undo titles
    /// are read with them). Paths match by the worktree key. UI thread.</summary>
    private void RefreshWorktreeTabs(string path)
    {
        foreach (MainWindow window in _windows)
        {
            foreach (Guid id in window.Tabs.WorktreeTabIds(path))
                window.SessionOf(id)?.RefreshRefs();
        }
    }

    /// <summary>
    /// A worktree was removed (its folder is gone): every window closes its tabs (<see cref="WindowTabs.CloseTab(Guid)"/>,
    /// their layouts unmounted and sessions disposed by the sync, none archived, no leave prompt: they asked before the
    /// removal), but not the window's last tab, which shows "Repo not found"; then, after that loop, the window forgets
    /// it (<see cref="WindowTabs.ForgetWorktree"/>: reopen stack, archive, a popped-out tab of it just stowed included,
    /// and closed groups). Paths match by the worktree key (a linked parent resolved). UI thread.
    /// </summary>
    internal void CloseRemovedWorktree(string path)
    {
        foreach (MainWindow window in _windows.ToList())
        {
            window.Apply(model =>
            {
                Guid? last = null;
                foreach (Guid id in model.WorktreeTabIds(path))
                {
                    if (model.Tabs.Count > 1)
                        model.CloseTab(id);
                    else
                        last = id;
                }

                model.ForgetWorktree(path);
                if (last is { } kept && model.Tabs.FirstOrDefault(tab => tab.Id == kept)?.Path is { } folder)
                    model.ApplyFolderChecks([(kept, folder, false)]);
            });
        }
    }

    /// <summary>
    /// The folder of <paramref name="session"/>'s tab is gone while it is open
    /// (<see cref="RepoTabSession.FolderGone"/>: a worktree removed outside this tab, a deleted repo): the tab shows
    /// "Repo not found" at once (<see cref="WindowTabs.ShowFolderGone"/>), and the sync unmounts its layout, which
    /// disposes the session. Nothing when its tab is gone. UI thread. Ported from WindowModel.swift at 76522de.
    /// </summary>
    internal void ShowFolderGone(RepoTabSession session)
    {
        if (TabOf(session) is { } found)
            found.Window.Apply(model => model.ShowFolderGone(found.Id));
    }

    /// <summary>Each tab of the worktree <paramref name="path"/> with unsaved editor text, window by window, shows and
    /// asks (<see cref="AskThenAsync"/>). True when none cancelled (a window closed meanwhile counts as answered). A
    /// window with no tab that asks, or no tab whose folder has the worktree's name, is passed over with no I/O, in the
    /// click's turn; else those tabs' folders are matched off the UI thread (<see cref="WindowTabs.WorktreeMatcher"/>:
    /// their links read).</summary>
    private async Task<bool> AskBeforeRemovingWorktreeAsync(string path)
    {
        foreach (MainWindow window in _windows.ToList())
        {
            if (!_windows.Contains(window) || Asking(window, null).Count == 0)
                continue;
            // Only the tabs whose folder has the worktree's name can be it (no I/O): none, and the click's turn goes on.
            PathFlavor flavor = PathFlavor.Host;
            string name = flavor.LastComponent(flavor.Standardized(path));
            (Guid Id, string Path)[] folders = [.. window.Tabs.Tabs
                .Where(tab => tab.Path is { } folder && flavor.KeysEqual(flavor.LastComponent(flavor.Standardized(folder)), name))
                .Select(tab => (tab.Id, tab.Path!))];
            if (folders.Length == 0)
                continue;
            Func<string?, bool> matches = window.Tabs.WorktreeMatcher(path);
            List<Guid> ids = await Task.Run(() => folders.Where(each => matches(each.Path)).Select(each => each.Id).ToList());
            if (!_windows.Contains(window) || Asking(window, ids).Count == 0)
                continue;
            if (_askingToClose.Contains(window))
                return false;
            Show(window);
            if (!await AskThenAsync(window, ids, () => { }) && _windows.Contains(window))
                return false;
        }

        return true;
    }

    // The onboarding.

    /// <summary>
    /// The launch's sweep of the demo repositories an earlier run left behind (a quit or crash during the tour), started
    /// on a worker by <see cref="App"/> before the windows open (the Mac's removeLeftoverDemos); it never faults. The
    /// onboarding's demo creation waits for it (<see cref="OnboardingModel"/>), so a sweep never deletes this run's
    /// demo. Completed when none runs.
    /// </summary>
    internal Task LeftoverSweep { get; init; } = Task.CompletedTask;

    /// <summary>
    /// Starts the onboarding over <paramref name="window"/> at <paramref name="step"/> (on the tour, at the stop
    /// <paramref name="stop"/> names, <see cref="TourStops.IndexOf"/>), as the Mac's WindowModel.startOnboarding (WindowModel.swift 2181-2204 at
    /// dc864cb): what is open over the window closes first (the palette, the file search, the Settings window, its
    /// dialogs), then the model is wired to this window: its demo tab (<see cref="OpenDemoTab"/>,
    /// <see cref="CloseDemoTab"/>), its spotlight and tour stops (<see cref="TourHostOf"/>), the Skip onboarding
    /// confirmation and its end (<see cref="EndOnboarding"/>). Nothing
    /// when the window runs one already, is gone, or while quitting. UI thread.
    /// <para>
    /// The Mac's openAfterOnboarding (folders opened from outside during the onboarding, opened when it ends) is not
    /// ported: on Windows a second launch during the onboarding only brings the window forward and its folders are not
    /// opened later (<see cref="App.OnRedirectedActivation"/>), and a first launch with paths gets Stay from the gate
    /// (<see cref="OnboardingGate"/>), so no folder arrives meanwhile.
    /// </para>
    /// <para>
    /// The card shows at once, also while the launch's <see cref="LeftoverSweep"/> still runs (a start in the launch's
    /// first moments): only the tour's demo creation waits for it, so the sweep never sees this run's demo.
    /// </para>
    /// </summary>
    internal void StartOnboarding(
        MainWindow window, OnboardingModel.Step step = OnboardingModel.Step.Welcome, string? stop = null)
    {
        if (_quitting || window.Onboarding is not null || !_windows.Contains(window))
            return;

        CommandPalette.Of(window)?.Close(restoreFocus: false);
        FileSearchModal.Of(window)?.Close(restoreFocus: false);
        CloseSettings();
        HideDialogs(window);
        // The shown tab's AI cards (result, Suggest All, Catch Up), as the Mac's closeModals.
        window.SelectedSession?.CloseAI();
        var onboarding = new OnboardingModel(
            this, ((App)Application.Current).StatePaths,
            openDemo: path => OpenDemoTab(window, path),
            closeDemo: () => CloseDemoTab(window),
            end: () => _ = EndOnboarding(window),
            confirmSkipAll: () => ConfirmSkipOnboardingAsync(window),
            leftoverSweep: LeftoverSweep,
            cloneRequest: closed => CloneRequest(window, closed),
            finishClone: (outcome, keep) => FinishOnboardingClone(window, outcome, keep),
            tour: TourHostOf(window));
        window.Onboarding = onboarding;
        onboarding.Start(step, stop);
    }

    /// <summary>What the onboarding's tour drives in <paramref name="window"/> (the Mac's startOnboarding spotlight and
    /// stops): its spotlight, the stops for its context read when the tour starts (layout preset, tab position, Show AI
    /// features, whether it is a workspace's window), the demo tab's layout while it is the selected tab, and where a
    /// target is now.</summary>
    private TourHost TourHostOf(MainWindow window) => new(
        window.Spotlight,
        () => TourStops.Stops(
            new TourContext(CurrentLayoutPreset, CurrentTabPosition, AISetup.Shared.ShowFeatures,
                window.Workspace is not null),
            Shortcuts),
        () => window.Tabs.DemoTabId is { } demo && window.Tabs.SelectedTabId == demo
            ? window.SelectedMenuHost as RepoLayoutView
            : null,
        target => SpotlightTargets.RectOf(target, window));

    /// <summary>
    /// Ends <paramref name="window"/>'s onboarding without marking it done (its Finish and Skip mark it first, then
    /// call this; WindowModel.endOnboarding, WindowModel.swift 2213 at dc864cb): the demo tab closes, then its
    /// repository is removed off the UI thread; the clone step's clones open (the Mac's close() opens its
    /// pendingClones), a clone still running goes on in a Welcome tab (<see cref="MainWindow.AdoptWelcomeClone"/>, the
    /// Mac's adoptWelcome), and the shown tab takes the keyboard back. Nothing when none runs. Returns the demo's
    /// removal (completed when none runs). UI thread.
    /// </summary>
    internal Task EndOnboarding(MainWindow window) => EndOnboarding(window, closing: false);

    /// <summary><see cref="EndOnboarding(MainWindow)"/>; <paramref name="closing"/>: the window is about to close, so
    /// no tab takes the keyboard. Returns the demo's removal (<see cref="OnboardingModel.DiscardDemo"/>; completed when
    /// none runs). Closing, nothing opens and a clone still running in the clone step stops (the Mac's
    /// endOnboarding(openingQueued: false)).</summary>
    private Task EndOnboarding(MainWindow window, bool closing)
    {
        if (window.Onboarding is not { } onboarding)
            return Task.CompletedTask;
        Task removal = onboarding.DiscardDemo();
        bool open = !closing && !_quitting && _windows.Contains(window);
        // Before the card goes: the running clone's form leaves the card's tree and the model's handler.
        (IReadOnlyList<string> clones, CloneFormView? running) = onboarding.Release(handOver: open);
        window.Onboarding = null;
        if (!open)
            return removal;
        foreach (string folder in clones)
            OpenRepo(window, folder);
        // After the clones: one opened in the selected Welcome tab never takes the running clone's tab.
        if (running is not null)
            window.AdoptWelcomeClone(running);
        window.FocusShownTab();
        return removal;
    }

    /// <summary>A clone of <paramref name="window"/>'s onboarding ended (its clone step; the Mac's welcome.open
    /// during the onboarding): handled as the Clone dialog's (<see cref="FinishClone"/>, its toasts), but a clone that
    /// went through goes into the recent repos at once and to <paramref name="keep"/>, to open when the onboarding
    /// ends. Nothing once the window closed. UI thread.</summary>
    internal void FinishOnboardingClone(MainWindow window, CloneOutcome outcome, Action<string> keep)
    {
        if (_quitting || !_windows.Contains(window))
            return;
        FinishClone(window, outcome, folder =>
        {
            keep(folder);
            _ = AddRecentAsync(folder);
        });
    }

    /// <summary>
    /// Ends <paramref name="window"/>'s onboarding (not done) for its close: the card goes and the demo tab closes, then
    /// its demo's removal is waited for at most <see cref="DemoRemovalTimeout"/>, the window hidden meanwhile with
    /// <paramref name="hide"/>. Never faults. UI thread.
    /// </summary>
    private async Task EndOnboardingForCloseAsync(MainWindow window, bool hide)
    {
        try
        {
            Task removal = EndOnboarding(window, closing: true);
            if (removal.IsCompleted)
                return;
            if (hide)
                window.AppWindow.Hide();
            await Task.WhenAny(removal, Task.Delay(DemoRemovalTimeout));
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Onboarding end (window closing)", error);
        }
    }

    /// <summary>
    /// Opens the tour's demo repository <paramref name="path"/> in a new tab of <paramref name="window"/> and selects it
    /// (<see cref="WindowTabs.OpenDemoTab"/>): never the Welcome tab, never in the recent repos (it does not go through
    /// <see cref="OpenRepo"/>), no terminal drawer, in no worktree box or group. The session and the workspace file
    /// never save it (<see cref="WindowTabs.SavedTabs"/>, which <see cref="Builder"/>'s windows are built from), and
    /// <see cref="MoveTab"/> refuses it (<see cref="WindowTabs.MoveRefusal"/>). False when the window is gone. UI
    /// thread.
    /// </summary>
    internal bool OpenDemoTab(MainWindow window, string path)
    {
        if (_quitting || !_windows.Contains(window))
            return false;
        window.Apply(model => model.OpenDemoTab(path));
        return true;
    }

    /// <summary>Closes <paramref name="window"/>'s demo tab with its session, not onto the reopen stack or the archive
    /// (<see cref="WindowTabs.CloseDemoTab"/>); nothing when the window is gone or has none. UI thread.</summary>
    internal void CloseDemoTab(MainWindow window)
    {
        if (_windows.Contains(window) && window.Tabs.DemoTabId is not null)
            window.Apply(model => model.CloseDemoTab());
    }

    /// <summary>Skip onboarding's confirmation over <paramref name="window"/> (WindowModel.swift 2193-2201 at dc864cb):
    /// Skip is the default button, as the action is not destructive; the appearance picks not written yet are said to
    /// be lost. True when confirmed; false when cancelled or another dialog is up.</summary>
    private static async Task<bool> ConfirmSkipOnboardingAsync(MainWindow window)
    {
        if (window.Content?.XamlRoot is not { } root)
            return false;
        string lost = window.Onboarding?.HasUnappliedAppearance == true
            ? " Your appearance choices won't be saved."
            : "";
        (ConfirmChoice? choice, _) = await ConfirmDialog.ChooseAsync(
            root, new DialogText("Skip the onboarding?"),
            new DialogText("You can run it again from Help › Show Onboarding… or Settings › General." + lost), "Skip",
            secondary: null, cancel: "Cancel", isDestructive: false, asksAlways: false);
        return choice == ConfirmChoice.Primary;
    }

    /// <summary>The dialogs up in <paramref name="window"/> (ContentDialogs: confirmations, forms, the interactive
    /// rebase sheet) close, as cancelled (the Mac's modal = nil and closeModals).</summary>
    private static void HideDialogs(MainWindow window)
    {
        if (window.Content?.XamlRoot is not { } root)
            return;
        foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(root))
        {
            if (popup.Child is ContentDialog dialog)
                dialog.Hide();
        }
    }

    // Moving a tab to another window.

    /// <summary>The windows a tab of <paramref name="source"/> can move to: every other open window, in the order they
    /// opened.</summary>
    public IReadOnlyList<MainWindow> MoveDestinations(MainWindow source) =>
        _windows.Where(window => window != source).OrderBy(window => window.Sequence).ToList();

    /// <summary>Why the tab <paramref name="id"/> cannot move from <paramref name="source"/> to
    /// <paramref name="destination"/> now (<see cref="WindowTabs.MoveRefusal"/>); null when it can. No I/O: menus
    /// build their entries with it.</summary>
    public string? MoveRefusal(Guid id, MainWindow source, MainWindow destination)
    {
        if (_quitting || !_windows.Contains(source) || !_windows.Contains(destination)
            || source.Workspace?.IsClosing == true || destination.Workspace?.IsClosing == true)
            return "The tab or the window is gone.";
        WorkspaceDocument? from = source.Workspace;
        return WindowTabs.MoveRefusal(
            id, source.Tabs, from, from is null ? 0 : WindowsOf(from).Count, destination.Tabs, destination.Workspace);
    }

    /// <summary>
    /// Moves the tab <paramref name="id"/> from <paramref name="source"/> to <paramref name="destination"/> (Move Tab to
    /// Window ›, a tab dragged onto another window), refused before anything changes (<see cref="MoveRefusal"/>; the
    /// reason shows as a toast in the source window). The tab goes alone, the source's multi-selection ends, and it is
    /// selected in the destination, which comes forward. A source left with no tab closes on the next turn, after the
    /// menu or the drag that moved it has finished with it. The menu and the drag go through
    /// <see cref="TryMoveTabAsync"/>, which asks first about unsaved editor text. Adopt never pops an archived tab out
    /// of the destination here: <see cref="MoveRefusal"/> refuses a repo the destination has, in the same call.
    /// </summary>
    public bool MoveTab(Guid id, MainWindow source, MainWindow destination)
    {
        if (MoveRefusal(id, source, destination) is { } reason)
        {
            source.ShowToast(ToastKind.Warning, "Move Tab to Window", reason, null);
            return false;
        }

        WindowTabs.MovedTab? moved = null;
        source.Apply(model =>
        {
            model.ClearSelection();
            moved = model.DetachTab(id);
        });
        if (moved is null)
        {
            source.ShowToast(ToastKind.Warning, "Move Tab to Window", "The tab or the window is gone.", null);
            return false;
        }

        destination.Apply(model => model.Adopt(moved));
        if (source.Tabs.Tabs.Count == 0)
        {
            source.DispatcherQueue.TryEnqueue(() =>
            {
                if (_windows.Contains(source) && source.Tabs.Tabs.Count == 0)
                    _ = TryCloseWindowAsync(source);
            });
        }

        Show(destination);
        _store.Schedule();
        return true;
    }

    /// <summary>Move Tab to Window › and a tab dragged onto another window: a tab with unsaved editor text asks first
    /// (<see cref="AskThenAsync"/>) and moves only after Save or Don't Save (<see cref="MoveTab"/>, its refusal checked
    /// again); a Cancel keeps it here. A refused move, or one with nothing to ask, runs <see cref="MoveTab"/> in this
    /// call, as before. UI thread.</summary>
    internal Task<bool> TryMoveTabAsync(Guid id, MainWindow source, MainWindow destination)
    {
        if (MoveRefusal(id, source, destination) is not null || Asking(source, [id]).Count == 0)
            return Task.FromResult(MoveTab(id, source, destination));
        if (_askingToClose.Contains(source))
            return Task.FromResult(false);
        bool moved = false;
        return Moved(AskThenAsync(source, [id], () => moved = MoveTab(id, source, destination)));

        async Task<bool> Moved(Task<bool> asked) => await asked && moved;
    }

    /// <summary>
    /// Where a drag of <paramref name="unit"/> released outside <paramref name="source"/> goes (TabDragOut.outcome): the
    /// other Histq window under the pointer, for a lone tab it may move to. Null, and the drag snaps back, for a worktree
    /// box or a group, no Histq window there, or a refused move (its reason as a toast in the source window).
    /// </summary>
    public MainWindow? DropTarget(MainWindow source, TabArrangement.Unit unit)
    {
        nint hit;
        try
        {
            hit = WindowAtCursor.Root();
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Tab drop target (snapped back)", error);
            return null;
        }

        MainWindow? destination = hit == 0 ? null : _windows.Find(window => window != source && window.Handle == hit);
        if (destination is null || unit is not TabArrangement.Unit.Tab tab)
            return null;
        if (MoveRefusal(tab.Id, source, destination) is { } reason)
        {
            source.ShowToast(ToastKind.Warning, "Move Tab to Window", reason, null);
            return null;
        }

        return destination;
    }

    // The session.

    /// <summary>The workspace a new window opened from <paramref name="window"/> joins: its own while open, else none.</summary>
    private WorkspaceDocument? OpenWorkspaceOf(MainWindow? window) =>
        window?.Workspace is { IsClosing: false } workspace && _workspaces.Contains(workspace) ? workspace : null;

    /// <summary>A workspace window whose workspace is closing or gone: a window opened from it would be Untitled (no
    /// fallback to an unguarded window), so none is.</summary>
    private bool LeavesItsWorkspace(MainWindow? window) => window?.Workspace is not null && OpenWorkspaceOf(window) is null;

    /// <summary>
    /// The session as it is now: the Untitled windows, front first, then one layout per open workspace (its windows
    /// numbered with the same order), then the kept layouts of the workspaces not open now; and every open workspace's
    /// file as its windows have it, a closing one (Close Workspace) included, with whether it is read-only.
    /// </summary>
    private SessionStore.Snapshot Capture()
    {
        var untitled = new List<SavedWindow>();
        var placed = new Dictionary<MainWindow, WorkspaceLayout.Window>();
        for (int order = 0; order < _windows.Count; order++)
        {
            MainWindow window = _windows[order];
            if (window.Workspace is null)
                untitled.Add(window.Saved(order));
            else
                placed[window] = window.LayoutWindow(order);
        }

        var layouts = new List<WorkspaceLayout>();
        var files = new Dictionary<string, (Func<WorkspaceFile> Build, bool IsReadOnly)>(PathFlavor.Host.KeyComparer);
        foreach (WorkspaceDocument workspace in _workspaces)
        {
            List<MainWindow> members = WindowsOf(workspace);
            if (members.Count == 0)
                continue;
            if (!workspace.IsClosing)
                layouts.Add(new WorkspaceLayout(workspace.Key, true, [.. members.Select(window => placed[window])]));
            if (files.ContainsKey(workspace.Key))
                continue;
            try
            {
                files[workspace.Key] = (Builder(workspace, members, ProfileLibrary.Profiles), workspace.IsReadOnly);
            }
            catch (Exception error)
            {
                CrashLog.Recovered("Workspace capture (file not written this pass)", error);
            }
        }

        layouts.AddRange(WorkspaceLayouts.Kept(
            _layouts, layouts.Select(layout => layout.Path), RecentWorkspaces.Paths, _windows.Count));
        return new SessionStore.Snapshot(new SavedSession(untitled, layouts.Count == 0 ? null : layouts), files);
    }

    /// <summary>The open windows of <paramref name="workspace"/> in its file's order, windows added since after them in
    /// the order they opened.</summary>
    private List<MainWindow> WindowsOf(WorkspaceDocument workspace)
    {
        List<Guid> order = workspace.WindowOrder;
        return _windows.Where(window => window.Workspace == workspace)
            .OrderBy(window => order.IndexOf(window.WindowId) is var at && at >= 0 ? at : int.MaxValue)
            .ThenBy(window => window.Sequence)
            .ToList();
    }

    /// <summary><paramref name="workspace"/>'s file as <paramref name="members"/> have it now, with the profiles of
    /// <paramref name="library"/> (a snapshot of <see cref="ProfileLibrary.Profiles"/>) its tabs picked or Settings
    /// edited (<see cref="WorkspaceDocument.Build"/>).</summary>
    private static WorkspaceFile Build(
        WorkspaceDocument workspace, List<MainWindow> members, IReadOnlyList<Profile> library) =>
        workspace.Build([.. members.Select(window => window.Tabs.LiveWindow(window.WindowId))], library: library);

    /// <summary>
    /// <paramref name="workspace"/>'s file as <paramref name="members"/> have it now, built later on the session writer's
    /// chain (building may read the disk, so never on the UI thread): the windows' tabs and a copy of the document are
    /// taken here, so the build never reads what the UI thread changes meanwhile. <paramref name="library"/> is a
    /// snapshot of <see cref="ProfileLibrary.Profiles"/> (an immutable store's list).
    /// </summary>
    private static Func<WorkspaceFile> Builder(
        WorkspaceDocument workspace, List<MainWindow> members, IReadOnlyList<Profile> library)
    {
        List<WorkspaceFile.LiveWindow> windows = [.. members.Select(window => window.Tabs.LiveWindow(window.WindowId))];
        WorkspaceDocument copy = workspace.Copy();
        return () =>
        {
            try
            {
                return copy.Build(windows, library: library);
            }
            catch (Exception error)
            {
                // The store reports it as the file's failed write (its label says so).
                CrashLog.Recovered("Workspace capture (file not written this pass)", error);
                throw;
            }
        };
    }

    /// <summary>A workspace write finished (<see cref="SessionStore.WriteResult"/>, on the UI thread): its outcome is
    /// kept and its windows' labels show it.</summary>
    private void OnWorkspaceWritten(string key, Exception? error)
    {
        foreach (WorkspaceDocument workspace in _workspaces.Where(open => PathFlavor.Host.KeysEqual(open.Key, key)))
        {
            if (error is not null)
                Trace.WriteLine($"Histq: workspace not saved: {error.Message}");
            workspace.RecordWrite(error);
            foreach (MainWindow window in WindowsOf(workspace))
                window.ShowWorkspace();
        }
    }

    /// <summary>A restored window waiting to be opened: its place among the windows (front first; a workspace window
    /// with no saved layout after them) and how it opens.</summary>
    private sealed record Placed(int Order, Func<MainWindow> Open);

    /// <summary>Reads the workspaces of the launch off the UI thread, then opens every window of the session.</summary>
    private async Task RestoreWithWorkspacesAsync(SessionStore.Loaded? loaded, List<string> paths)
    {
        List<(string Path, WorkspaceDocument.Opened Read)> opened;
        try
        {
            opened = await Task.Run(() => ReadWorkspaces(paths));
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Workspace reopen (none reopened)", error);
            opened = [];
        }

        // The await resumes on the UI thread (its SynchronizationContext); nothing awaits this task.
        try
        {
            Place(loaded, opened);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Session restore", error);
            if (_windows.Count == 0)
                Open(null, null, null);
            _store.Start(Capture);
        }
    }

    /// <summary>Each workspace file that reads (<see cref="WorkspaceDocument.Open"/>, 8 MB cap, received paths never
    /// probed under UNC); one that does not is logged and left out. Runs on a worker.</summary>
    private static List<(string Path, WorkspaceDocument.Opened Read)> ReadWorkspaces(List<string> paths)
    {
        var opened = new List<(string, WorkspaceDocument.Opened)>();
        foreach (string path in paths)
        {
            try
            {
                opened.Add((path, WorkspaceDocument.Open(path)));
            }
            catch (Exception error)
            {
                Trace.WriteLine($"Histq: workspace not reopened: {error.Message}");
            }
        }

        return opened;
    }

    /// <summary>
    /// Opens the Untitled windows of <paramref name="loaded"/> and the windows of the <paramref name="workspaces"/> read
    /// (one file named by two layouts opens once), back to front so the front one ends in front; one Welcome window when
    /// there is none. Each workspace then seeds the writer with its file as captured now (and fills its profile baseline,
    /// offering to import the profiles it lacks: <see cref="OfferProfileImportAsync"/>), and the capture starts.
    /// </summary>
    private void Place(SessionStore.Loaded? loaded, List<(string Path, WorkspaceDocument.Opened Read)> workspaces)
    {
        var placed = new List<Placed>();
        IReadOnlySet<string> missing = loaded?.Missing ?? NoneMissing;
        foreach (SavedWindow saved in loaded?.Session.Windows ?? [])
        {
            placed.Add(new Placed(saved.Group, () => Open(saved, model => model.Restore(
                saved.Tabs, saved.SelectedTab, missing, saved.ManualTabGroups, saved.ClosedTabGroups), null)));
        }

        var restored = new List<WorkspaceDocument>();
        foreach (var (path, read) in workspaces)
        {
            if (_workspaces.Exists(open => PathFlavor.Host.KeysEqual(open.Key, read.Document.Key)))
                continue;
            placed.AddRange(PlaceWorkspace(read, path));
            restored.Add(read.Document);
        }

        if (placed.Count == 0)
            Open(null, null, null);
        OpenBackToFront(placed);
        foreach (WorkspaceDocument workspace in restored)
        {
            Seed(workspace);
            _ = OfferProfileImportAsync(workspace);
        }

        _store.Start(Capture);
    }

    /// <summary>
    /// The windows of the workspace <paramref name="read"/> as its file has them, with the frames, order, selection and
    /// collapsed groups of its layout (the entry at <paramref name="layoutPath"/>, else at its key), which leaves the
    /// kept layouts; with none, each window gets a system frame and its first shown tab. The workspace joins the open
    /// ones now; its windows open when the caller runs them (<see cref="OpenBackToFront"/>), then it seeds the writer
    /// (<see cref="Seed"/>).
    /// </summary>
    private List<Placed> PlaceWorkspace(WorkspaceDocument.Opened read, string? layoutPath)
    {
        PathFlavor flavor = PathFlavor.Host;
        WorkspaceDocument workspace = read.Document;
        string path = layoutPath ?? workspace.Key;
        WorkspaceLayout? layout = _layouts.Find(entry => flavor.KeysEqual(entry.Path, path));
        _layouts.RemoveAll(entry => flavor.KeysEqual(entry.Path, path) || flavor.KeysEqual(entry.Path, workspace.Key));
        var places = new Dictionary<Guid, WorkspaceLayout.Window>();
        foreach (WorkspaceLayout.Window window in layout?.Windows ?? [])
            places.TryAdd(window.Id, window);
        _workspaces.Add(workspace);

        IReadOnlySet<string> missing = read.Resolved.Missing;
        return [.. read.Resolved.Windows.Select(window =>
        {
            places.TryGetValue(window.Id, out WorkspaceLayout.Window? place);
            var collapsed = new HashSet<Guid>(place?.CollapsedGroups ?? []);
            int selected = WorkspaceLayouts.SelectedTab(window, place?.SelectedPath, collapsed);
            IReadOnlyList<SavedTabGroup>? groups = WorkspaceLayouts.TabGroups(window, collapsed);
            SavedWindow? frame = place is null
                ? null
                : new SavedWindow(place.X, place.Y, place.Width, place.Height, 0, 0, true, []);
            return new Placed(place?.Group ?? int.MaxValue, () => Open(
                frame,
                model => model.Restore(window.Tabs, selected, missing, groups, window.ClosedTabGroups, read.RepoKeys),
                workspace,
                window.Id));
        })];
    }

    /// <summary>Opens <paramref name="placed"/> back to front (stable for equal places), so the front one ends active.</summary>
    private static void OpenBackToFront(List<Placed> placed)
    {
        List<Placed> ordered = [.. placed.OrderBy(entry => entry.Order)];
        for (int index = ordered.Count - 1; index >= 0; index--)
            ordered[index].Open();
    }

    /// <summary>An opened workspace's file as its windows have it now is what the writer has: written only once it
    /// changes. Its file goes first in Recent Workspaces.</summary>
    private void Seed(WorkspaceDocument workspace)
    {
        try
        {
            _store.Seed(workspace.Key, Build(workspace, WindowsOf(workspace), ProfileLibrary.Profiles));
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Workspace seed (written at the next pass)", error);
        }

        AddRecentWorkspace(workspace.Key);
    }

    /// <summary>
    /// Opens a window (not saved yet; the caller schedules a save) at <paramref name="frame"/> when it fits on a display,
    /// in <paramref name="workspace"/> (null: Untitled) with <paramref name="windowId"/> as its id there, its tabs
    /// restored by <paramref name="restore"/> (null: one Welcome tab). A workspace window's tabs are guarded
    /// (<see cref="WindowTabs()"/>), an Untitled one's are the user's own (<see cref="WindowTabs.ForUserTabs"/>).
    /// Untitled windows that join a workspace by Save As keep their model, so the probes (folder checks, repo keys, the
    /// content's "received" check, tab moves) pick guarded or own by <see cref="MainWindow.Workspace"/> when they run,
    /// not by the model's kind. (The model's own deferred-check state, <see cref="WindowTabs.Tab.IsChecking"/>, still
    /// follows its kind: such a window's reopened tabs are not held back until their check returns.)
    /// </summary>
    private MainWindow Open(
        SavedWindow? frame, Action<WindowTabs>? restore, WorkspaceDocument? workspace, Guid? windowId = null)
    {
        WindowTabs tabs = workspace is null ? WindowTabs.ForUserTabs() : new WindowTabs();
        var window = new MainWindow(this, tabs, frame) { Sequence = ++_sequence };
        if (windowId is { } id)
            window.WindowId = id;
        window.Workspace = workspace;
        // Before Restore, which asks for the restored tabs' keys at its end.
        tabs.RepoKeysNeeded = requests => _ = Tracked(ReadRepoKeysAsync(window, requests));
        // A reopened (Ctrl+Shift+T) or popped-out tab shows at once; its folder is checked off the UI thread (UNC).
        tabs.FolderChecksNeeded = requests => _ = Tracked(CheckFoldersAsync(window, requests));
        window.Apply(model => restore?.Invoke(model));
        ApplyMinimumSize(window, grow: true);
        // A restore from maximized, or a move to a display of another scale, sets the minimum again.
        window.AppWindow.Changed += (_, args) =>
        {
            if (args.DidSizeChange || args.DidPresenterChange)
                ApplyMinimumSize(window, grow: false);
        };

        window.StateChanged += (_, _) => _store.Schedule();
        // Each change of the tabs: the sessions mounted take their tabs' logs (the restore's, mounted above, once the
        // window is listed below).
        window.StateChanged += (_, _) => KeepActivityLogs(window);
        window.Activated += (_, args) =>
        {
            if (args.WindowActivationState != WindowActivationState.Deactivated && _windows.Remove(window))
                _windows.Insert(0, window);
        };
        window.Closed += (_, _) =>
        {
            // A close that did not end the onboarding first (TryCloseWindowAsync and Exit do; Close Workspace from
            // another window of its workspace does not): it ends here, its demo removed without waiting.
            window.Onboarding?.Abandon();
            // Before the session's own close steps: every tab's AI chat turn stops, so nothing more is sent.
            StopAIChats(window);
            EndTerminals(window);
            OnClosed(window);
            QueueActivityLogDrop(window);
        };
        _windows.Insert(0, window);
        KeepActivityLogs(window);
        window.Activate();
        return window;
    }

    /// <summary>
    /// After a change of <paramref name="window"/>'s tabs (its content in line with them): each mounted repo session
    /// logs into its tab's Activity log, made for the tab's folder the first time (a tab that now shows another folder,
    /// a Located repo, starts a new one), and the logs of tabs no window has any more are dropped once this turn is over,
    /// so a tab moved to another window (detached, then adopted) keeps its log. UI thread.
    /// </summary>
    private void KeepActivityLogs(MainWindow window)
    {
        foreach (WindowTabs.Tab tab in window.Tabs.Tabs)
        {
            if (tab.Path is not { } path || window.SessionOf(tab.Id) is not { } session)
                continue;
            if (!_activityLogs.TryGetValue(tab.Id, out var kept) || !string.Equals(kept.Path, path, StringComparison.Ordinal))
            {
                kept = (path, []);
                _activityLogs[tab.Id] = kept;
            }

            session.UseActivityLog(kept.Log);
        }

        QueueActivityLogDrop(window);
    }

    private void QueueActivityLogDrop(MainWindow window)
    {
        if (_activityDropQueued || _activityLogs.Count == 0)
            return;
        _activityDropQueued = window.DispatcherQueue.TryEnqueue(DropGoneActivityLogs);
    }

    /// <summary>The Activity logs of tabs no open window has (closed, archived, or in a window that closed).</summary>
    private void DropGoneActivityLogs()
    {
        _activityDropQueued = false;
        var open = new HashSet<Guid>(_windows.SelectMany(window => window.Tabs.Tabs.Select(tab => tab.Id)));
        foreach (Guid id in _activityLogs.Keys.Where(id => !open.Contains(id)).ToList())
            _activityLogs.Remove(id);
    }

    /// <summary>A window closed: each of its tabs' AI chat stops its running turn (its partial answer is saved), as the
    /// Mac's windowWillClose stops its sessions' chats (HistqApp.swift at ee39bcc, 1052-1062). Windows: the window's
    /// TabContentHost, whose Closed handler is added first, has usually disposed its layouts' sessions by now (which stops
    /// their chats too); this stops every mounted tab's turn whatever the handlers' order. A chat never made is not made.
    /// UI thread.</summary>
    private static void StopAIChats(MainWindow window)
    {
        foreach (WindowTabs.Tab tab in window.Tabs.Tabs)
        {
            try
            {
                window.SessionOf(tab.Id)?.StopAIChat();
            }
            catch (Exception error)
            {
                CrashLog.Recovered("AI chat stop (window closed)", error);
            }
        }
    }

    /// <summary>A window closed: its tabs' shells end (off the UI thread, not waited for), as the Mac's windowWillClose
    /// ends its sessions' terminals (HistqApp.swift at ee39bcc, 1063-1064). UI thread; never throws.</summary>
    private static void EndTerminals(MainWindow window)
    {
        try
        {
            window.Terminals.EndAll();
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Terminals end (window closed)", error);
        }
    }

    /// <summary>
    /// A window closed. During File › Exit nothing changes. The last window quits, saving the session with it (its
    /// workspace stays open for the next launch); the Settings window closes with the last one, so the process exits. Another window leaves the session; when it was the last window of
    /// its workspace, the workspace closes as Close Workspace closes it (its file written one last time, its layout kept
    /// with <c>open</c> false).
    /// </summary>
    private void OnClosed(MainWindow window)
    {
        if (!_windows.Contains(window))
            return;

        if (_quitting)
        {
            // File › Exit saved the session with every window already; the chats its closes stopped are saved before
            // the process ends.
            _windows.Remove(window);
            if (_windows.Count == 0)
            {
                if (!AIChatModel.WaitForStores(WriteFlushTimeout))
                    Trace.WriteLine("Histq: AI chat saves still running at quit");
                CloseSettings();
                RunQuitHook();
            }

            return;
        }

        if (_windows.Count == 1)
        {
            // The last window: quit, saving the session while the window is still in it.
            _store.Flush();
            FlushWrites();
            _windows.Remove(window);
            CloseSettings();
            RunQuitHook();
            return;
        }

        // While the window is still listed: its file is written with it.
        if (window.Workspace is { IsClosing: false } workspace && _workspaces.Contains(workspace)
            && WindowsOf(workspace).Count == 1)
            FinishWorkspace(workspace);
        _windows.Remove(window);
        _store.Schedule();
    }

    private async Task ChooseFolderAsync(MainWindow window)
    {
        // The await resumes on the UI thread; the window may have closed meanwhile.
        if (await PickFolderAsync(window) is not { } path || _quitting || !_windows.Contains(window))
            return;

        OpenRepo(window, path);
    }

    /// <summary>The launch arguments <see cref="OpenAtLaunchAsync"/> opens (<see cref="LaunchEntry"/>), in order. Runs on
    /// a worker.</summary>
    internal static IReadOnlyList<(string Path, bool IsWorkspace)> LaunchEntries(IReadOnlyList<string> paths) =>
        [.. paths.Select(LaunchEntry).OfType<(string Path, bool IsWorkspace)>()];

    /// <summary>A launch argument as <see cref="OpenAtLaunchAsync"/> opens it: a workspace file (by its extension, as on
    /// the Mac; opening it reports a file that cannot be read), an existing folder, else null. Runs on a worker.</summary>
    private static (string Path, bool IsWorkspace)? LaunchEntry(string argument)
    {
        try
        {
            string path = Path.GetFullPath(argument);
            if (path.EndsWith(WorkspaceExtension, StringComparison.OrdinalIgnoreCase))
                return (path, true);
            return Directory.Exists(path) ? (path, false) : null;
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException
                                          or UnauthorizedAccessException)
        {
            Trace.WriteLine($"Histq: launch argument skipped: {error.Message}");
            return null;
        }
    }

    private async Task LocateRepoAsync(MainWindow window, Guid id)
    {
        // The await resumes on the UI thread; the window may have closed meanwhile.
        if (await PickFolderAsync(window) is not { } path || _quitting || !_windows.Contains(window))
            return;

        bool located = false;
        // An archive entry for the folder pops out: the popped-out tab's unsaved editor text asks first.
        if (await TryOpenArchivedAsync(window, model => model.OpensArchived(path),
                model => located = model.Locate(id, path)) && located)
            _ = AddRecentAsync(path);
    }

    /// <summary>A folder picker owned by <paramref name="window"/> (one picker at a time): the folder picked, or null
    /// (cancelled, a library or other virtual folder with no path, a picker already open or failing).</summary>
    internal async Task<string?> PickFolderAsync(MainWindow window)
    {
        if (_picking)
            return null;
        _picking = true;
        try
        {
            var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
            picker.FileTypeFilter.Add("*");
            // An unpackaged app's picker needs its owner window.
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(window));
            StorageFolder? folder = await picker.PickSingleFolderAsync();
            return string.IsNullOrEmpty(folder?.Path) ? null : folder.Path;
        }
        catch (Exception error)
        {
            Trace.WriteLine($"Histq: folder picker failed: {error.Message}");
            return null;
        }
        finally
        {
            _picking = false;
        }
    }

    /// <summary>Puts <paramref name="path"/> first in the recent repos on the write worker, then has the open windows'
    /// Welcome pages list them again.</summary>
    private async Task AddRecentAsync(string path)
    {
        await Persist(() => RecentRepos.Add(path), "recent repos");
        // The await resumes on the UI thread (its SynchronizationContext); only windows still open are told.
        foreach (MainWindow window in _windows)
            window.ShowRecentRepos();
    }

    /// <summary>Puts the workspace file <paramref name="key"/> first in Recent Workspaces on the write worker.</summary>
    private void AddRecentWorkspace(string key) => _ = Persist(() => RecentWorkspaces.Add(key), "recent workspaces");

    /// <summary>
    /// Runs <paramref name="write"/> on a worker after every write queued before it (call it on the UI thread). The
    /// returned task ends once it ran; it never faults (a failure is only logged: the value stays for this run).
    /// </summary>
    private Task Persist(Action write, string what)
    {
        _writes = _writes.ContinueWith(
            _ =>
            {
                try
                {
                    write();
                }
                catch (Exception error)
                {
                    Trace.WriteLine($"Histq: {what} not saved: {error.Message}");
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.Default);
        return _writes;
    }

    /// <summary>Quitting: waits (a few seconds at most each) for the queued preference writes, so the last open is kept,
    /// for the profile saves still running, so a profile change made just before the quit is kept, and for the AI chats'
    /// saves, so a turn stopped by the quit keeps its question and partial answer.</summary>
    private void FlushWrites()
    {
        if (!_writes.Wait(WriteFlushTimeout))
            Trace.WriteLine("Histq: preference writes still running at quit");
        if (!ProfileLibrary.WaitForSaves(WriteFlushTimeout))
            Trace.WriteLine("Histq: profile saves still running at quit");
        if (!AIChatModel.WaitForStores(WriteFlushTimeout))
            Trace.WriteLine("Histq: AI chat saves still running at quit");
    }

    /// <summary>Counts <paramref name="check"/> (a repo key read or a folder check, which never faults) in
    /// <see cref="_pendingChecks"/> until it has applied its result. Call it on the UI thread.</summary>
    private async Task Tracked(Task check)
    {
        _pendingChecks++;
        try
        {
            await check;
        }
        finally
        {
            _pendingChecks--;
        }
    }

    /// <summary>Reads the repo keys and linked worktree flags off the UI thread and hands them to the window's tabs,
    /// unless it closed meanwhile. A workspace window's folders are read as received ones
    /// (<see cref="RepoGroupKey.KeyAndLink"/>: nothing under a UNC or device path), an Untitled window's as the user's
    /// own.</summary>
    private async Task ReadRepoKeysAsync(MainWindow window, IReadOnlyList<(Guid Id, string Path)> requests)
    {
        bool own = window.Workspace is null;
        List<(Guid Id, string Path, string? Key, bool Linked)> keys;
        try
        {
            keys = await Task.Run(() => requests.Select(request =>
            {
                (string? key, bool linked) = RepoKey(request.Path, own);
                return (request.Id, request.Path, key, linked);
            }).ToList());
        }
        catch (Exception error)
        {
            Trace.WriteLine($"Histq: repo keys not read: {error.Message}");
            return;
        }

        // The await resumes on the UI thread (its SynchronizationContext). Nothing awaits this task, so a failure here
        // would otherwise go unseen.
        try
        {
            if (_windows.Contains(window))
                window.Apply(model => model.ApplyRepoKeys(keys));
        }
        catch (Exception error)
        {
            CrashLog.Recovered("ApplyRepoKeys (tab row not brought in line)", error);
        }
    }

    /// <summary>Checks the folders off the UI thread and hands the result to the window's tabs, unless it closed
    /// meanwhile: an Untitled window's as the user's own (<see cref="SavedSession.IsUserRepository"/>), a workspace
    /// window's as received ones (<see cref="SavedSession.IsRepository(string)"/>: a UNC or device folder is never
    /// probed and shows "Repo not found").</summary>
    private async Task CheckFoldersAsync(MainWindow window, IReadOnlyList<(Guid Id, string Path)> requests)
    {
        Func<string, bool> isRepository = window.Workspace is null ? SavedSession.IsUserRepository : SavedSession.IsRepository;
        // One folder whose check throws counts as not found, without stopping the others.
        bool Exists(string path)
        {
            try
            {
                return isRepository(path);
            }
            catch (Exception error)
            {
                Trace.WriteLine($"Histq: folder not checked: {error.Message}");
                return false;
            }
        }

        List<(Guid Id, string Path, bool Exists)> checks;
        try
        {
            checks = await Task.Run(() => requests
                .Select(request => (request.Id, request.Path, Exists(request.Path))).ToList());
        }
        catch (Exception error)
        {
            // Never left checking (blank): every folder asked for shows "Repo not found".
            Trace.WriteLine($"Histq: folders not checked: {error.Message}");
            checks = [.. requests.Select(request => (request.Id, request.Path, false))];
        }

        // The await resumes on the UI thread (its SynchronizationContext). Nothing awaits this task, so a failure here
        // would otherwise go unseen.
        try
        {
            if (_windows.Contains(window))
                window.Apply(model => model.ApplyFolderChecks(checks));
        }
        catch (Exception error)
        {
            CrashLog.Recovered("ApplyFolderChecks (tab row not brought in line)", error);
        }
    }

    /// <summary>session.json could not be written (<see cref="SessionStore.SessionWriteFailed"/>, marshalled to the UI
    /// thread): a failure toast in the front window; none while quitting or with no window left. The toast says only
    /// that (the error, with its paths, goes to the trace log).</summary>
    public void ShowSessionWriteFailed()
    {
        if (!_quitting && _windows.Count > 0)
            _windows[0].ShowToast("Session not saved", "Histq couldn't save the session.");
    }

    /// <summary>
    /// The repository key of a tab: its git common dir as Windows resolves it (links followed, the on-disk case), so two
    /// spellings of one repository share a key; the standardized path when that cannot be read (a volume mounted only
    /// as a folder). <paramref name="own"/>: one of the user's own folders, read under a UNC path too. A received folder's
    /// key is the real path <see cref="RepoGroupKey.Of(string)"/> walked without following a link, never opened here
    /// (opening follows links, which could reach a share). With it, whether the folder is a linked worktree, read in the
    /// same walk (<see cref="RepoGroupKey.KeyAndLink"/>, <see cref="RepoGroupKey.KeyAndLinkOfUserFolder"/>).
    /// </summary>
    private static (string? Key, bool Linked) RepoKey(string folder, bool own)
    {
        if (!own)
            return RepoGroupKey.KeyAndLink(folder);
        (string? key, bool linked) = RepoGroupKey.KeyAndLinkOfUserFolder(folder);
        return (key is null ? null : FinalPath.Of(key) ?? key, linked);
    }
}
