using System.Reflection;
#if HISTQ_QA
using Histq.App.Graph;
#endif
using Histq.App.Repo;
using Histq.App.Shell;
using Histq.App.Shell.Dialogs;
using Histq.App.Shell.Tabs;
using Histq.App.Terminal;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
#if HISTQ_QA
using Microsoft.UI.Xaml.Automation;
#endif
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;
using Windows.Graphics;
using WinRT.Interop;

namespace Histq.App;

/// <summary>
/// The main window: Mica (BaseAlt) where supported, else DesktopAcrylic, else a solid WindowBaseColor (macOS WindowGlass
/// base, Theme/Palette.xaml).
/// The content extends into a 48 epx title bar that is the tab row (design header-and-tab-row.md §1, layout B; Shell/
/// TitleBar, with the app menu); the page sheet under it is joined to the selected tab (§3.2), with the command bar
/// (Shell/CommandBar) on top and the selected tab's content (<see cref="TabContentHost"/>) under it; the 30 epx footer
/// is the gap under the sheet; toasts (<see cref="ToastHost"/>) show at its bottom right. One window's tabs are a
/// <see cref="WindowTabs"/>, changed only through <see cref="Apply"/>, which brings the title bar's tab row
/// (<see cref="TabStrip"/>) in line with them. With the tab position Left (design §4, <see cref="TabPositions"/>) the
/// title bar holds only the logo and the caption buttons, the tabs show in the vertical panel
/// (<see cref="VerticalTabsPanel"/>) left of the sheet, and its selected row joins the sheet's left edge. View › Move
/// Tabs to the Left / Top switches every window at once (<see cref="SetTabPosition"/>).
/// </summary>
public sealed partial class MainWindow : Window
{
    /// <summary>The entry assembly's informational version without its +commit suffix (the build's Version).</summary>
    private static string Version { get; } =
        (Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? "0.0.0").Split('+')[0];

    /// <summary>A saved frame smaller than this (physical pixels) is not restored.</summary>
    private const int MinRestoredWidth = 400;
    private const int MinRestoredHeight = 300;

    /// <summary>The app's windows: the app menu's and the command bar's actions go through it.</summary>
    internal WindowManager Manager { get; }

    /// <summary>This window's tabs; change them only through <see cref="Apply"/>.</summary>
    internal WindowTabs Tabs { get; }

    /// <summary>This window's tabs' terminals (their shells and drawers); its close ends them.</summary>
    internal WindowTerminals Terminals { get; }

    /// <summary>The command bar: the Repository commands' keys run through its buttons
    /// (<see cref="Shell.CommandBar.RunRepoCommand"/>).</summary>
    internal Shell.CommandBar CommandBar => AppCommandBar;

    /// <summary>The window in the Window menu: its selected tab's title.</summary>
    internal string MenuTitle => Tabs.SelectedIndex is { } index ? DisplayText.Sanitize(Tabs.Tabs[index].Title) : "Histq";

    /// <summary>The window as Move Tab to Window › lists it (TabMenu.windowTitle): its selected tab's title, then its
    /// workspace's name or "Untitled", sanitized.</summary>
    internal string MoveTitle =>
        (Tabs.SelectedIndex is { } index ? DisplayText.Sanitize(Tabs.Tabs[index].Title) : "New Tab") + " \u2014 "
        + (Workspace is { } workspace ? DisplayText.Sanitize(workspace.Name) : "Untitled");

    /// <summary>The workspace the window belongs to; null for an Untitled window. Setting it shows its label in the
    /// command bar.</summary>
    internal WorkspaceDocument? Workspace
    {
        get => _workspace;
        set
        {
            _workspace = value;
            ShowWorkspace();
        }
    }

    /// <summary>The window's id in its workspace file: the file's on restore, else a new one. Stable while it is open.</summary>
    internal Guid WindowId { get; set; } = Guid.NewGuid();

    /// <summary>The window's place in the order the windows opened (a workspace's windows that are not in its file yet
    /// are written in this order).</summary>
    internal long Sequence { get; init; }

    /// <summary>The window's handle (a tab dropped on it is found by the window under the pointer).</summary>
    internal nint Handle => WindowNative.GetWindowHandle(this);

    /// <summary>The tabs or the frame changed: the session is saved (<see cref="WindowManager"/>).</summary>
    internal event EventHandler? StateChanged;

    /// <summary>Where the tabs show: the app's position as the window opens (<see cref="WindowManager.CurrentTabPosition"/>),
    /// then each switch (<see cref="SetTabPosition"/>). Only the view it names is synced.</summary>
    private TabPosition _tabPosition;

    // The inputs SheetPath was last built from, so a layout pass that changed nothing does not rebuild it.
    private Rect _sheetRect;
    private Rect? _sheetTab;
    private bool _sheetBuilt;

    /// <summary>The window's last frame in the normal (not minimized or maximized) state, in physical screen pixels:
    /// what the session saves, read without touching a closing window.</summary>
    private RectInt32 _frame;

    private WorkspaceDocument? _workspace;

    /// <summary>The close was asked about already (<see cref="CloseConfirmed"/>): AppWindow.Closing lets it
    /// through.</summary>
    private bool _closeConfirmed;

    // The footer's running status: the session it follows (the selected tab's), the ring's SpinnerDelay timer and the
    // title's pulse (made once, in AttachRunningStatus).
    private RepoTabSession? _runningSession;
    private DispatcherQueueTimer? _runningSpinnerTimer;
    private Storyboard? _runningPulse;

#if HISTQ_QA
    private GraphCanvas? _qaGraph;

    /// <summary>
    /// The commit graph the spike harness sets its rows in and drives: made on first use and shown in place of the
    /// selected tab's content (the graph is the tab content of a spike run).
    /// </summary>
    internal GraphCanvas GraphCanvas => _qaGraph ??= ContentHost.ShowQaContent(NewQaGraph());

    /// <summary>
    /// QA bisect switch: while true, RootGrid.LayoutUpdated no longer rebuilds the sheet (selection and RootGrid size
    /// changes still do). The spike harness sets it for the scroll probe only.
    /// </summary>
    internal bool QaNoSheetLayoutHook { get; set; }

    /// <summary>QA counters, reset and read by the spike harness around the scroll probe.</summary>
    internal int QaLayoutUpdatedCount { get; set; }

    /// <summary><see cref="UpdateSheet"/> calls that ran past its early return (the sheet was rebuilt).</summary>
    internal int QaSheetUpdateCount { get; set; }

    /// <summary>TransformToVisual calls made by this window for the selected tab's bounds (the joined sheet).</summary>
    internal int QaTransformToVisualCount { get; set; }
#endif

    /// <param name="manager">The app's windows.</param>
    /// <param name="tabs">The window's tabs; the caller restores them through <see cref="Apply"/>.</param>
    /// <param name="saved">The saved window whose frame it takes, when that frame fits on a display; null for a new
    /// window.</param>
    internal MainWindow(WindowManager manager, WindowTabs tabs, SavedWindow? saved)
    {
        Manager = manager;
        Tabs = tabs;
        InitializeComponent();
        // Before the first Apply, whose Sync reconciles it.
        Terminals = new WindowTerminals(this);
        Title = "Histq";
        // Settings › General › Notifications, read off the UI thread (once for every window).
        ToastHost.FollowLevel(manager.Preferences);

        // In the constructor, so the system title bar never shows first. Tall needs ExtendsContentIntoTitleBar first.
        ExtendsContentIntoTitleBar = true;
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        StyleCaptionButtons(AppWindow.TitleBar);

        // The app menu's shortcuts, Alt and F10 on the root, so they work wherever the focus is.
        AppTitleBar.Attach(this, RootGrid);
        AppCommandBar.Attach(this);
        ContentHost.Attach(this);

        // Apply rebuilds the joined sheet in the same input event, so it moves in the same frame as the tab highlight;
        // the strip's scroll and selection slide steps (no layout pass) and every layout pass (resize, scale change,
        // title bar insets) catch position changes.
        AppTitleBar.TabStrip.GeometryChanged += (_, _) => UpdateSheet();
        // Attached and hooked once, whatever the position: a switch only shows or hides it.
        VerticalTabs.Attach(this);
        // The list's scroll moves the selected row (no layout pass): the joined sheet follows it.
        VerticalTabs.GeometryChanged += (_, _) => UpdateSheet();
        _tabPosition = manager.CurrentTabPosition;
        if (_tabPosition == TabPosition.Left)
            ShowTabPosition();
#if HISTQ_QA
        RootGrid.LayoutUpdated += (_, _) =>
        {
            QaLayoutUpdatedCount++;
            if (!QaNoSheetLayoutHook)
                UpdateSheet();
        };
        // Only while the bisect switch is on, so a size change still rebuilds the sheet without the layout hook.
        RootGrid.SizeChanged += (_, _) =>
        {
            if (QaNoSheetLayoutHook)
                UpdateSheet();
        };
#else
        RootGrid.LayoutUpdated += (_, _) => UpdateSheet();
#endif

        if (MicaController.IsSupported())
            SystemBackdrop = new MicaBackdrop { Kind = MicaKind.BaseAlt };
        else if (DesktopAcrylicController.IsSupported())
            SystemBackdrop = new DesktopAcrylicBackdrop();
        else
            RootGrid.Background = PaletteResources.Brush("WindowBaseBrush");

        VersionText.Text = $"v{Version}";
        AttachRunningStatus();
        AttachActivityLog();
        // The Mac's didBecomeActive (6830fd9): the shown tab reloads its stale code host lists, so a pull request opened
        // in the browser gets its graph chip, also with the PRs tab hidden. The store's StaleAfter bounds it (a switch
        // between Histq's own windows activates one too); its reads run off the UI thread.
        Activated += (_, args) =>
        {
            if (args.WindowActivationState != WindowActivationState.Deactivated)
                ContentHost.SelectedSession?.RefreshHostingIfStale();
        };

        if (saved is not null)
            RestoreFrame(saved);
        _frame = new RectInt32(AppWindow.Position.X, AppWindow.Position.Y, AppWindow.Size.Width, AppWindow.Size.Height);
        AppWindow.Changed += OnAppWindowChanged;
        AppWindow.Closing += OnAppWindowClosing;
    }

    /// <summary>Closes the window now: its close was asked about already (<see cref="WindowManager.TryCloseWindowAsync"/>,
    /// File › Exit, Close Workspace), so AppWindow.Closing does not ask again.</summary>
    internal void CloseConfirmed()
    {
        _closeConfirmed = true;
        try
        {
            Close();
        }
        catch
        {
            // The window stays open: its next close asks again.
            _closeConfirmed = false;
            throw;
        }
    }

    /// <summary>The title-bar close, Alt+F4 or the taskbar's Close: with unsaved editor text in a tab it is cancelled and
    /// asks first (<see cref="WindowManager.TryCloseWindowAsync"/>, which closes the window once none cancels); else it
    /// closes at once, as before.</summary>
    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_closeConfirmed || !Manager.AsksBeforeClosing(this))
            return;
        args.Cancel = true;
        _ = Manager.TryCloseWindowAsync(this);
    }

    /// <summary>
    /// Runs <paramref name="change"/> on the tabs, then brings the content, the command bar and the footer in line with
    /// them (the tab's content swaps in this call, so in the same frame) and saves the session.
    /// </summary>
    internal void Apply(Action<WindowTabs> change)
    {
        change(Tabs);
        if (_tabPosition == TabPosition.Left)
            VerticalTabs.Sync(Tabs);
        else
            AppTitleBar.TabStrip.Sync(Tabs);
        ContentHost.Sync(Tabs);
        AppCommandBar.Update();
        UpdateFooter();
        UpdateSheet();
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Where the window's tabs show now.</summary>
    internal TabPosition TabPosition => _tabPosition;

    /// <summary>
    /// View › Move Tabs to the Left / Top (<see cref="WindowManager.SetTabPosition"/>): the tabs swap between the title
    /// bar's strip and the vertical panel at once, the selection kept. The view now shown is synced (the other was not
    /// while hidden) and the joined sheet is built anew.
    /// </summary>
    internal void SetTabPosition(TabPosition position)
    {
        if (position == _tabPosition)
            return;
        _tabPosition = position;
        ShowTabPosition();
        if (position == TabPosition.Left)
        {
            VerticalTabs.RevealOnNextSync();
            VerticalTabs.Sync(Tabs);
        }
        else
        {
            // Shown first (ShowTabPosition), so its layout and Passthrough rects follow this sync.
            AppTitleBar.TabStrip.Sync(Tabs);
        }

        _sheetBuilt = false;
        UpdateSheet();
    }

    /// <summary>Shows the view of <see cref="_tabPosition"/>: the title bar with or without its strip, the vertical
    /// panel or not, and the sheet's leading edge beside it.</summary>
    private void ShowTabPosition()
    {
        bool left = _tabPosition == TabPosition.Left;
        AppTitleBar.SetTabsOnLeft(left);
        VerticalTabs.Visibility = left ? Visibility.Visible : Visibility.Collapsed;
        double inset = SheetTabShape.SheetInset;
        SheetArea.Margin = new Thickness(inset + (left ? VerticalTabs.Width : 0), 0, inset, 0);
    }

    /// <summary>Shows a failure toast at the window's bottom right (a refused tab move, a session not saved), titled as
    /// given.</summary>
    internal void ShowToast(string title, string? detail) => Toasts.Show(title, detail);

    /// <summary>Shows a toast of <paramref name="kind"/> (<see cref="ToastHost.Show(ToastKind, string, string?, string?,
    /// ToastAction?, object?, string?, ToastAskAI?)"/>): a failure's hint as <paramref name="detail"/> and git's whole redacted
    /// <paramref name="message"/> behind its Copy button; <paramref name="owner"/>'s cards close with
    /// <see cref="DismissToasts"/>; a failure's <paramref name="askAI"/> is its Ask AI.</summary>
    internal void ShowToast(
        ToastKind kind, string title, string? detail, string? message, ToastAction? action = null, object? owner = null,
        ToastAskAI? askAI = null) =>
        Toasts.Show(kind, title, detail, message, action, owner, askAI: askAI);

    /// <summary>Closes the toasts of <paramref name="owner"/> (a tab's layout that closed). UI thread.</summary>
    internal void DismissToasts(object owner) => Toasts.DismissOwned(owner);

    /// <summary>
    /// Shows a fetch's failure toast (<paramref name="title"/>, its hint <paramref name="detail"/>, git's
    /// <paramref name="message"/>) whose unknown host key can be trusted: its "Trust Host…" action opens
    /// <see cref="TrustHostDialog"/> over this window (the card stays while another dialog is up here) with
    /// <paramref name="host"/>, <paramref name="scan"/> and <see cref="RepoTabSession.TrustHostKeyAsync"/>; once the host
    /// is trusted and the dialog closed, <paramref name="retry"/> runs (once). The card is <paramref name="owner"/>'s and
    /// keyed by <paramref name="hostKey"/>: two tabs failing on one host get a card each, each with its own retry.
    /// <paramref name="askAI"/>: its Ask AI. UI thread.
    /// </summary>
    internal void ShowHostKeyToast(
        string title, string? detail, string? message, Func<CancellationToken, Task<HostKeyTrust.Host?>> host,
        Func<HostKeyTrust.Host, CancellationToken, Task<HostKeyTrust.Scan>> scan, Func<Task> retry, object owner,
        string hostKey, ToastAskAI? askAI = null) =>
        Toasts.Show(ToastKind.Failure, title, detail, message, new ToastAction("Trust Host…", () =>
        {
            if (Content?.XamlRoot is not { } root || DialogGate.IsShowing(root))
                return false;
            _ = TrustHostAsync(root, host, scan, retry);
            return true;
        }), owner, hostKey, askAI);

    /// <summary>The Trust Host dialog, then the retry when the host was trusted. Never throws (logged).</summary>
    private static async Task TrustHostAsync(
        XamlRoot root, Func<CancellationToken, Task<HostKeyTrust.Host?>> host,
        Func<HostKeyTrust.Host, CancellationToken, Task<HostKeyTrust.Scan>> scan, Func<Task> retry)
    {
        try
        {
            if (await TrustHostDialog.AskAsync(root, host, scan, RepoTabSession.TrustHostKeyAsync))
                await retry();
        }
        catch (Exception error)
        {
            CrashLog.Recovered("MainWindow.TrustHost", error);
        }
    }

    /// <summary>Shows a success toast titled <paramref name="title"/> (<c>Undo Commit "Fix login"</c>), no detail.</summary>
    internal void ShowSuccess(string title) => Toasts.ShowSuccess(title);

    /// <summary>The recent repos changed (saved after an open): its Welcome page lists them again.</summary>
    internal void ShowRecentRepos() => ContentHost.ShowRecentRepos();

    /// <summary>The selected tab's mounted repo session (<see cref="TabContentHost.SelectedSession"/>); null for a
    /// tab without one. UI thread.</summary>
    internal RepoTabSession? SelectedSession => ContentHost.SelectedSession;

    /// <summary>Tab <paramref name="id"/>'s mounted repo session (<see cref="TabContentHost.SessionOf"/>). UI
    /// thread.</summary>
    internal RepoTabSession? SessionOf(Guid id) => ContentHost.SessionOf(id);

    /// <summary>The selected tab's mounted repo layout as its menus' host (<see cref="TabContentHost.MenuHostOf"/>); null
    /// for a tab without one. UI thread.</summary>
    internal Sidebar.IRepoMenuHost? SelectedMenuHost =>
        Tabs.SelectedTabId is { } id ? ContentHost.MenuHostOf(id) : null;

    /// <summary><see cref="SelectedSession"/> changed (<see cref="TabContentHost.SelectedSessionChanged"/>). UI
    /// thread.</summary>
    internal event Action<RepoTabSession?>? SelectedSessionChanged
    {
        add => ContentHost.SelectedSessionChanged += value;
        remove => ContentHost.SelectedSessionChanged -= value;
    }

    /// <summary>
    /// The window as the session saves it: its own native "group" <paramref name="order"/> (front first; Windows has no
    /// native window tabs, so each window is alone in its group), its normal frame in physical screen pixels, its tabs.
    /// </summary>
    internal SavedWindow Saved(int order) =>
        new(_frame.X, _frame.Y, _frame.Width, _frame.Height, Group: order, TabIndex: 0, IsSelectedInGroup: true,
            Tabs.SavedTabs, Tabs.SavedSelectedIndex, Tabs.SavedTabGroups, Tabs.SavedClosedGroups);

    /// <summary>The window as <c>session.json</c> keeps a workspace window (<see cref="WorkspaceLayout"/>): as
    /// <see cref="Saved"/>, with its selected tab's path and its collapsed groups instead of its tabs (those are in
    /// the workspace file).</summary>
    internal WorkspaceLayout.Window LayoutWindow(int order) =>
        Tabs.LayoutWindow(WindowId, _frame.X, _frame.Y, _frame.Width, _frame.Height, order);

    /// <summary>The workspace label in the command bar from <see cref="Workspace"/> as it is now (name, read-only, last
    /// write's error).</summary>
    internal void ShowWorkspace() => AppCommandBar.ShowWorkspace(_workspace);

    /// <summary>
    /// Takes the saved frame (physical screen pixels, as <see cref="Saved"/> writes it) when it is big enough and its
    /// top edge lies on a display's work area, so the title bar can always be reached; else the system places the window.
    /// A frame wider or taller than that work area (a corrupt or hand-edited session) is cut to it, moved to its edge
    /// on that axis.
    /// </summary>
    private void RestoreFrame(SavedWindow saved)
    {
        if (!double.IsFinite(saved.X) || !double.IsFinite(saved.Y) || !double.IsFinite(saved.Width)
            || !double.IsFinite(saved.Height) || saved.Width < MinRestoredWidth || saved.Height < MinRestoredHeight
            || Math.Abs(saved.X) > int.MaxValue / 2 || Math.Abs(saved.Y) > int.MaxValue / 2
            || saved.Width > int.MaxValue / 2 || saved.Height > int.MaxValue / 2)
            return;

        var frame = new RectInt32((int)saved.X, (int)saved.Y, (int)saved.Width, (int)saved.Height);
        if (DisplayArea.GetFromRect(frame, DisplayAreaFallback.None) is not { } display)
            return;
        RectInt32 work = display.WorkArea;
        if (frame.Width > work.Width)
            frame = new RectInt32(work.X, frame.Y, work.Width, frame.Height);
        if (frame.Height > work.Height)
            frame = new RectInt32(frame.X, work.Y, frame.Width, work.Height);
        bool topOnScreen = frame.Y >= work.Y && frame.Y < work.Y + work.Height
            && frame.X < work.X + work.Width && frame.X + frame.Width > work.X;
        if (topOnScreen)
            AppWindow.MoveAndResize(frame);
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (!args.DidPositionChange && !args.DidSizeChange)
            return;
        if (sender.Presenter is OverlappedPresenter { State: not OverlappedPresenterState.Restored })
            return;
        _frame = new RectInt32(sender.Position.X, sender.Position.Y, sender.Size.Width, sender.Size.Height);
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// The footer's running status (RunningStatus, RepoActionBar.swift 249-300 at 888c259): the ring and the title in
    /// <see cref="PaletteResources.RunningStatusText"/>, the ring fading in (MotionStandardDuration) once SpinnerDelay
    /// passed, the title pulsing (SkeletonPulse, Loadable.swift at 888c259: opacity 1 to 0.45 over 0.9 s and back, none
    /// while Windows' animations are off); it follows the selected tab's session from now on, and lets it go when the
    /// window closes.
    /// </summary>
    private void AttachRunningStatus()
    {
        Brush brush = PaletteResources.RunningStatusText;
        RunningStatusText.Foreground = brush;
        RunningSpinner.Foreground = brush;
        RunningSpinner.OpacityTransition = new ScalarTransition
        {
            Duration = PaletteResources.TimeSpan("MotionStandardDuration"),
        };
        _runningSpinnerTimer = DispatcherQueue.CreateTimer();
        _runningSpinnerTimer.Interval = PaletteResources.TimeSpan("SpinnerDelay");
        _runningSpinnerTimer.IsRepeating = false;
        _runningSpinnerTimer.Tick += (_, _) =>
        {
            if (RunningStatus.Visibility != Visibility.Visible)
                return;
            RunningSpinner.IsActive = true;
            RunningSpinner.Opacity = 1;
        };

        var pulse = new DoubleAnimation
        {
            From = 1,
            To = 0.45,
            Duration = new Duration(TimeSpan.FromSeconds(0.9)),
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
        };
        Storyboard.SetTarget(pulse, RunningStatusText);
        Storyboard.SetTargetProperty(pulse, "Opacity");
        _runningPulse = new Storyboard();
        _runningPulse.Children.Add(pulse);

        ContentHost.SelectedSessionChanged += FollowRunning;
        Closed += (_, _) =>
        {
            ContentHost.SelectedSessionChanged -= FollowRunning;
            FollowRunning(null);
        };
        FollowRunning(ContentHost.SelectedSession);
    }

    /// <summary>The footer's Activity log button (MainView.swift 276-289 at d4011a0): on while a repo tab is selected; a
    /// click opens that tab's log (<see cref="OpenActivityLog"/>).</summary>
    private void AttachActivityLog()
    {
        void Follow(RepoTabSession? session) => ActivityLogButton.IsEnabled = session is not null;
        ActivityLogButton.Click += (_, _) => OpenActivityLog();
        ContentHost.SelectedSessionChanged += Follow;
        Closed += (_, _) => ContentHost.SelectedSessionChanged -= Follow;
        Follow(ContentHost.SelectedSession);
    }

    /// <summary>Opens the selected repo tab's Activity log (<see cref="ActivityLogDialog"/>), its times in the dateFormat
    /// preference; nothing without a repo tab selected or while another dialog is up. UI thread.</summary>
    internal void OpenActivityLog()
    {
        if (ContentHost.SelectedSession is { } session)
            _ = ActivityLogDialog.OpenAsync(Content?.XamlRoot, session, Manager.GraphLook.DateFormat);
    }

    /// <summary>The footer's running status follows <paramref name="session"/> (the selected tab's; null: none). Another
    /// tab's operation shows at once, its ring after the delay again. UI thread.</summary>
    private void FollowRunning(RepoTabSession? session)
    {
        if (ReferenceEquals(session, _runningSession))
            return;
        if (_runningSession is { } old)
            old.RunningChanged -= UpdateRunningStatus;
        _runningSession = session;
        if (session is not null)
            session.RunningChanged += UpdateRunningStatus;
        HideRunningStatus();
        UpdateRunningStatus();
    }

    /// <summary>
    /// Shows the followed session's newest running operation (<see cref="RepoTabSession.RunningTitle"/>, sanitized,
    /// with "…"), in the frame it started (the session adds it before its first await, then raises
    /// <see cref="RepoTabSession.RunningChanged"/>): the title at once, the ring after SpinnerDelay, the pulse from the
    /// start. A newer operation while one runs only swaps the title. Hidden when nothing runs. UI thread.
    /// </summary>
    private void UpdateRunningStatus()
    {
        if (_runningSession?.RunningTitle is not { } title)
        {
            HideRunningStatus();
            return;
        }

        RunningStatusText.Text = DisplayText.Sanitize(title) + "\u2026";
        if (RunningStatus.Visibility == Visibility.Visible)
            return;
        RunningStatus.Visibility = Visibility.Visible;
        _runningSpinnerTimer?.Start();
        if (new Windows.UI.ViewManagement.UISettings().AnimationsEnabled)
            _runningPulse?.Begin();
    }

    /// <summary>Nothing runs (or another tab was selected): the status collapses, its ring stops and goes back to
    /// transparent, the pulse stops. UI thread.</summary>
    private void HideRunningStatus()
    {
        _runningSpinnerTimer?.Stop();
        _runningPulse?.Stop();
        RunningSpinner.IsActive = false;
        RunningSpinner.Opacity = 0;
        RunningStatusText.Text = string.Empty;
        RunningStatus.Visibility = Visibility.Collapsed;
    }

#if HISTQ_QA
    /// <summary>The footer's running status as shown now: its title (null while collapsed) and whether its ring is
    /// shown (the SpinnerDelay passed). For the QA probes.</summary>
    internal (string? Title, bool SpinnerShown) QaRunningStatus =>
        (RunningStatus.Visibility == Visibility.Visible ? RunningStatusText.Text : null,
            RunningStatus.Visibility == Visibility.Visible && RunningSpinner.IsActive);
#endif

    /// <summary>The footer's path: the selected tab's folder, sanitized (none for a Welcome tab), its tooltip the same.</summary>
    private void UpdateFooter()
    {
        string path = DisplayText.Sanitize(Tabs.SelectedIndex is { } index ? Tabs.Tabs[index].Path : null);
        if (string.Equals(PathText.Text, path, StringComparison.Ordinal))
            return;
        PathText.Text = path;
        ToolTipService.SetToolTip(PathText, path.Length == 0 ? null : path);
    }

#if HISTQ_QA
    private static GraphCanvas NewQaGraph()
    {
        var graph = new GraphCanvas();
        AutomationProperties.SetName(graph, "Commit graph");
        return graph;
    }
#endif

    /// <summary>
    /// Rebuilds the joined sheet: inset 8 epx from the window's left and right edges (from the vertical tabs' trailing
    /// edge with the tabs on the left), from the title bar's bottom edge down to the footer's top, with the selected tab
    /// joined to it (its selected row, on the left).
    /// </summary>
    private void UpdateSheet()
    {
        bool left = _tabPosition == TabPosition.Left;
        double inset = SheetTabShape.SheetInset;
        double leading = left ? inset + VerticalTabs.Width : inset;
        double top = AppTitleBar.ActualHeight;
        var sheet = new Rect(
            leading,
            top,
            Math.Max(0, RootGrid.ActualWidth - leading - inset),
            Math.Max(0, RootGrid.ActualHeight - top - Footer.ActualHeight));
        Rect? tab = left ? SelectedRowBounds() : SelectedTabBounds();
        if (_sheetBuilt && sheet == _sheetRect && tab == _sheetTab)
            return;
        // A new Data lays the window out again (RootGrid.LayoutUpdated calls back here): counted by the strip's
        // layout-loop tripwire, which holds the sheet as it is for the rest of a turn that loops.
        if (!AppTitleBar.TabStrip.CountPass("MainWindow.UpdateSheet"))
            return;

#if HISTQ_QA
        QaSheetUpdateCount++;
#endif
        _sheetBuilt = true;
        _sheetRect = sheet;
        _sheetTab = tab;
        SheetPath.Data = SheetTabShape.Create(sheet, tab, joinedLeft: left);
    }

    /// <summary>
    /// The selected tab's bounds in RootGrid (and so SheetPath) coordinates as the strip shows it (mid-slide included),
    /// or null before layout, or while the tab is hidden or cut by the track's edge or a narrow window.
    /// </summary>
    private Rect? SelectedTabBounds()
    {
        TabStrip strip = AppTitleBar.TabStrip;
        if (strip.XamlRoot is null || strip.SelectedTabRect() is not { } tab)
            return null;
#if HISTQ_QA
        QaTransformToVisualCount++;
#endif
        return strip.TransformToVisual(RootGrid).TransformBounds(tab);
    }

    /// <summary>The vertical tabs' selected row in RootGrid (and so SheetPath) coordinates, or null before layout,
    /// for a pinned cell, or while the row is cut by the list's scrolled edge.</summary>
    private Rect? SelectedRowBounds()
    {
        if (VerticalTabs.XamlRoot is null || VerticalTabs.SelectedRowRect() is not { } row)
            return null;
#if HISTQ_QA
        QaTransformToVisualCount++;
#endif
        return VerticalTabs.TransformToVisual(RootGrid).TransformBounds(row);
    }

    /// <summary>
    /// Caption buttons (design §1): transparent backgrounds, hover fill white at 0.10, pressed 0.20; Close hover stays
    /// the system red. The system ignores alpha on foreground colors, so white at 0.85 (active) and 0.45 (inactive) are
    /// pre-blended over the window base (CaptionForegroundColor, CaptionInactiveForegroundColor).
    /// </summary>
    private static void StyleCaptionButtons(AppWindowTitleBar bar)
    {
        var foreground = PaletteResources.Color("CaptionForegroundColor");
        bar.ButtonBackgroundColor = Colors.Transparent;
        bar.ButtonInactiveBackgroundColor = Colors.Transparent;
        bar.ButtonHoverBackgroundColor = PaletteResources.Color("HoverFillColor");
        bar.ButtonPressedBackgroundColor = PaletteResources.Color("PressedFillColor");
        bar.ButtonForegroundColor = foreground;
        bar.ButtonHoverForegroundColor = foreground;
        bar.ButtonPressedForegroundColor = foreground;
        bar.ButtonInactiveForegroundColor = PaletteResources.Color("CaptionInactiveForegroundColor");
    }
}
