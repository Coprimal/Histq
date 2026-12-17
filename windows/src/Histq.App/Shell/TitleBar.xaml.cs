using Histq.App.Repo;
using Histq.App.Shell.Tabs;
using Histq.App.Terminal;
using Histq.Core;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using Windows.UI.Core;

namespace Histq.App.Shell;

/// <summary>
/// The window's title bar (design header-and-tab-row.md §1, ported from the logo of App/Window/HeaderToolbar.swift and
/// the main menu of App/HistqApp.swift at 6fa6d40): the logo, which opens the app menu (File with the workspace items,
/// Edit, View, Window, Help; Windows has no menu bar), the tab strip (<see cref="Tabs.TabStrip"/>), a free drag area and the caption buttons'
/// inset. Only the logo and the strip's items are Passthrough (<see cref="TitleBarRegions"/>); the rest is caption.
/// The menu holds only the items whose action works in this build; Mac-only items (Hide, Hide Others, Minimize,
/// Customize Toolbar, Merge All Windows) are left out. Its shortcuts and the tab shortcuts (<see cref="Accelerators"/>,
/// Ctrl for Cmd) work with the menu closed, and a lone Alt press or F10 opens it. While a tab press is held (a drag) the
/// Passthrough regions stay as they are.
/// </summary>
public sealed partial class TitleBar : UserControl
{
    private MainWindow _window = null!;
    private MenuFlyoutSubItem _windowMenu = null!;
    private MenuFlyoutItem _reopenItem = null!;
    private MenuFlyoutSubItem _recentWorkspacesMenu = null!;
    private MenuFlyoutItem _closeWorkspaceItem = null!;
    private MenuFlyoutItem _tabPositionItem = null!;
    private MenuFlyoutItem _terminalItem = null!;
    private MenuFlyoutItem _sidebarItem = null!;
    private MenuFlyoutItem _detailItem = null!;
    private readonly List<(RadioMenuFlyoutItem Item, LayoutPreset Preset)> _presetItems = [];
    private bool _terminalAfterMenu;
    private MenuFlyoutItem _undoItem = null!;
    private MenuFlyoutItem _redoItem = null!;

    /// <summary>Alt went down with no other key or click since: its release opens the app menu.</summary>
    private bool _altAlone;

    /// <summary>The tabs show in the vertical panel: the bar holds only the logo, a drag area and the caption buttons.
    /// </summary>
    private bool _tabsOnLeft;

    public TitleBar()
    {
        InitializeComponent();
    }

    /// <summary>The title bar's Passthrough regions; refreshed whenever the tab strip's geometry changes.</summary>
    internal TitleBarRegions Regions { get; private set; } = null!;

    /// <summary>The tab row, bound to the window's tabs (<see cref="MainWindow.Apply"/> syncs it).</summary>
    internal TabStrip TabStrip => Strip;

    /// <summary>
    /// Wires the title bar to <paramref name="window"/>: its Passthrough regions, and the app menu, whose shortcuts and
    /// Alt / F10 are taken on <paramref name="keyScope"/> (the window's root, so they work wherever the focus is).
    /// </summary>
    internal void Attach(MainWindow window, UIElement keyScope)
    {
        _window = window;
        Regions = new TitleBarRegions(
            window,
            BarGrid,
            LeftInsetColumn,
            RightInsetColumn,
            () => _tabsOnLeft ? [LogoButton] : Strip.InteractiveElements().Prepend(LogoButton),
            element => ReferenceEquals(element, LogoButton) ? null : Strip.ClipOf(element));
        Strip.Attach(window);
        Strip.GeometryChanged += (_, _) => Regions.Refresh();
        Strip.PressHeldChanged += (_, held) => Regions.Frozen = held;
        // A flyout anchored in the row (group, archive, closed groups, All Tabs) closed: the rects are set again.
        Strip.FlyoutClosed += (_, _) => Regions.RefreshAll();

        BuildAppMenu();
        Accelerators.Register(keyScope, window, OpenAppMenu);
        keyScope.KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
        keyScope.PreviewKeyDown += OnPreviewKeyDown;
        keyScope.PreviewKeyUp += OnPreviewKeyUp;
        keyScope.AddHandler(PointerPressedEvent, new PointerEventHandler((_, _) => _altAlone = false), true);
        window.Activated += (_, _) => _altAlone = false;
    }

    /// <summary>
    /// With the tabs on the left (design §4) the strip is not shown and only the logo stays Passthrough: the rest of
    /// the bar is caption. With the tabs on top, the strip is back. Its Passthrough rects are set again at once.
    /// </summary>
    internal void SetTabsOnLeft(bool left)
    {
        if (_tabsOnLeft == left)
            return;
        _tabsOnLeft = left;
        TabStripHost.Visibility = left ? Visibility.Collapsed : Visibility.Visible;
        Regions?.RefreshAll();
    }

    /// <summary>Opens the app menu under the logo, or closes it when it is open.</summary>
    internal void OpenAppMenu()
    {
        if (AppMenu.IsOpen)
        {
            AppMenu.Hide();
            return;
        }

        AppMenu.ShowAt(LogoButton, new FlyoutShowOptions
        {
            Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft,
            ShowMode = FlyoutShowMode.Standard,
        });
    }

    /// <summary>
    /// The app menu (HistqApp.swift makeMainMenu): File has New Window, New Tab, Open…, the workspace items (New
    /// Workspace, Open Workspace…, Recent Workspaces ›, Save Workspace As…, Close Workspace; WorkspaceCommands.cs), Close
    /// Tab, Reopen Closed Tab, Close Window and Exit (the app menu's Quit); View has Show Terminal (Hide Terminal while
    /// the selected tab's started drawer shows; HistqApp.swift 1911-1915 and 2014 at ee39bcc) and Move Tabs to the Left
    /// (Move Tabs to the Top while they are there; HistqApp.swift:1674-1700), and the layout items (HistqApp.swift
    /// 2013-2033 at d4ecc67: Hide / Show Sidebar and Detail, Classic, Stacked, Columns, Focus, Reset Layout; no
    /// shortcut text until their commands have shortcuts); Window has Maximize / Restore (Zoom) and
    /// the open windows. Edit has Undo and Redo (HistqApp.swift 1799-1800 at 52c12c9): the selected tab's operation
    /// journal, named after its next entry. Help keeps its place but stays disabled until the phase that brings its
    /// items (the onboarding).
    /// </summary>
    private void BuildAppMenu()
    {
        var file = new MenuFlyoutSubItem { Text = "File" };
        file.Items.Add(Item("New Window", AppCommand.NewWindow));
        file.Items.Add(Item("New Tab", AppCommand.NewTab));
        file.Items.Add(Item("Open…", AppCommand.Open));
        file.Items.Add(new MenuFlyoutSeparator());
        file.Items.Add(Plain("New Workspace", () => _window.Manager.NewWorkspace(_window)));
        file.Items.Add(Plain("Open Workspace…", () => _window.Manager.ChooseWorkspace(_window)));
        _recentWorkspacesMenu = new MenuFlyoutSubItem { Text = "Recent Workspaces" };
        file.Items.Add(_recentWorkspacesMenu);
        file.Items.Add(Plain("Save Workspace As…", () => _window.Manager.SaveWorkspaceAs(_window)));
        _closeWorkspaceItem = Plain("Close Workspace", () => _window.Manager.CloseWorkspace(_window));
        file.Items.Add(_closeWorkspaceItem);
        file.Items.Add(new MenuFlyoutSeparator());
        file.Items.Add(Item("Close Tab", AppCommand.CloseTab));
        _reopenItem = Item("Reopen Closed Tab", AppCommand.ReopenClosedTab);
        file.Items.Add(_reopenItem);
        file.Items.Add(Item("Close Window", AppCommand.CloseWindow));
        file.Items.Add(new MenuFlyoutSeparator());
        file.Items.Add(Item("Exit", AppCommand.Exit));

        var edit = new MenuFlyoutSubItem { Text = "Edit" };
        _undoItem = Item("Undo", AppCommand.Undo);
        _redoItem = Item("Redo", AppCommand.Redo);
        edit.Items.Add(_undoItem);
        edit.Items.Add(_redoItem);

        var view = new MenuFlyoutSubItem { Text = "View" };
        _terminalItem = Item("Show Terminal", AppCommand.ToggleTerminal, ToggleTerminalAfterMenu);
        view.Items.Add(_terminalItem);
        _sidebarItem = Plain("Hide Sidebar", () => _window.Manager.ToggleSidebar());
        view.Items.Add(_sidebarItem);
        _detailItem = Plain("Hide Detail", () => _window.Manager.ToggleDetail());
        view.Items.Add(_detailItem);
        _tabPositionItem = Plain(TabPositionTitle(), ToggleTabPosition);
        view.Items.Add(_tabPositionItem);
        view.Items.Add(new MenuFlyoutSeparator());
        foreach (LayoutPreset preset in new[]
                 { LayoutPreset.Classic, LayoutPreset.Stacked, LayoutPreset.Columns, LayoutPreset.Focus })
        {
            var item = new RadioMenuFlyoutItem { Text = preset.ToString(), GroupName = "LayoutPreset" };
            item.Click += (_, _) => _window.Manager.SetLayoutPreset(preset);
            _presetItems.Add((item, preset));
            view.Items.Add(item);
        }

        view.Items.Add(Plain("Reset Layout", () => _window.Manager.ResetLayout()));

        _windowMenu = new MenuFlyoutSubItem { Text = "Window" };
        AppMenu.Items.Add(file);
        AppMenu.Items.Add(edit);
        AppMenu.Items.Add(view);
        AppMenu.Items.Add(_windowMenu);
        AppMenu.Items.Add(new MenuFlyoutSubItem { Text = "Help", IsEnabled = false });
        AppMenu.Opening += (_, _) =>
        {
            _reopenItem.IsEnabled = _window.Tabs.CanReopenClosedTab;
            _closeWorkspaceItem.IsEnabled = _window.Workspace is { IsClosing: false };
            _tabPositionItem.Text = TabPositionTitle();
            UpdateTerminalItem();
            UpdateLayoutItems();
            UpdateHistoryItems();
            FillRecentWorkspaces();
            FillWindowMenu();
        };
    }

    /// <summary>
    /// Edit's Undo and Redo as the menu opens: enabled and named after the journal's next entry (<c>Undo Commit "Fix
    /// login"</c>, cut to 80 characters) when the selected tab can step it now (<see cref="RepoTabSession.Availability"/>),
    /// else "Undo" / "Redo" greyed (the command bar's History buttons say why). A click checks again.
    /// </summary>
    private void UpdateHistoryItems()
    {
        RepoTabSession? session = _window.SelectedSession;
        XamlRoot? root = _window.Content?.XamlRoot;
        foreach (var (item, redo) in new[] { (_undoItem, false), (_redoItem, true) })
        {
            string verb = redo ? "Redo" : "Undo";
            HistoryAvailability availability = session is not null && root is not null
                ? session.Availability(redo, root)
                : new HistoryAvailability(false, verb);
            item.IsEnabled = availability.IsEnabled;
            item.Text = availability.IsEnabled ? DisplayText.Sanitize(availability.ToolTip, 80) : verb;
        }
    }

    /// <summary>View › Show / Hide Terminal as the menu opens: "Hide Terminal" while the selected tab's drawer shows a
    /// started shell (a pending drawer's item starts it), greyed without a repo tab's session (a Welcome
    /// tab).</summary>
    private void UpdateTerminalItem()
    {
        TerminalDrawerState state = _window.Tabs.SelectedTabId is { } tab ? _window.Terminals.StateOf(tab) : default;
        _terminalItem.Text = state.Shown && !state.IsPending ? "Hide Terminal" : "Show Terminal";
        _terminalItem.IsEnabled = _window.SelectedSession is not null;
    }

    /// <summary>
    /// View's layout items as the menu opens (HistqApp.swift validateMenuItem at d4ecc67): the current preset checked;
    /// Hide / Show Sidebar and Detail named after their toggle, and enabled as the Mac's canTogglePanel: a repo tab
    /// (not a Welcome tab), the sidebar not hidden by Focus, the detail not hidden by Focus or by an open pull request
    /// outside Stacked. The presets and Reset Layout stay enabled, as on the Mac.
    /// </summary>
    private void UpdateLayoutItems()
    {
        WindowManager manager = _window.Manager;
        LayoutPreset current = manager.CurrentLayoutPreset;
        foreach ((RadioMenuFlyoutItem item, LayoutPreset preset) in _presetItems)
            item.IsChecked = preset == current;
        RepoTabSession? session = _window.SelectedSession;
        _sidebarItem.Text = manager.ShowSidebar ? "Hide Sidebar" : "Show Sidebar";
        _sidebarItem.IsEnabled = session is not null && current != LayoutPreset.Focus;
        _detailItem.Text = manager.ShowDetail ? "Hide Detail" : "Show Detail";
        _detailItem.IsEnabled = session is not null && current != LayoutPreset.Focus
            && !(session.OpenHosted is HostedItem.PullRequest && current != LayoutPreset.Stacked);
    }

    /// <summary>The View menu's tab position item: where the tabs would go.</summary>
    private string TabPositionTitle() =>
        _window.TabPosition == TabPosition.Left ? "Move Tabs to the Top" : "Move Tabs to the Left";

    /// <summary>Moves every window's tabs to the other side (<see cref="WindowManager.SetTabPosition"/>).</summary>
    private void ToggleTabPosition() => _window.Manager.SetTabPosition(
        _window.TabPosition == TabPosition.Left ? TabPosition.Top : TabPosition.Left);

    /// <summary>A menu item with no shortcut that runs <paramref name="action"/>.</summary>
    private static MenuFlyoutItem Plain(string text, Action action)
    {
        var item = new MenuFlyoutItem { Text = text };
        item.Click += (_, _) => action();
        return item;
    }

    /// <summary>Recent Workspaces: the files opened lately, most recent first (a pick opens it; its path is the
    /// tooltip), then Clear Menu. Built from the list in memory each time the menu opens, never checking the disk.</summary>
    private void FillRecentWorkspaces()
    {
        _recentWorkspacesMenu.Items.Clear();
        PathFlavor flavor = PathFlavor.Host;
        foreach (string path in _window.Manager.RecentWorkspaces.Paths)
        {
            var item = new MenuFlyoutItem
            {
                Text = DisplayText.Sanitize(Path.GetFileNameWithoutExtension(flavor.LastComponent(path))),
            };
            ToolTipService.SetToolTip(item, DisplayText.Sanitize(path));
            item.Click += (_, _) => _window.Manager.OpenWorkspace(path, _window);
            _recentWorkspacesMenu.Items.Add(item);
        }

        if (_recentWorkspacesMenu.Items.Count > 0)
            _recentWorkspacesMenu.Items.Add(new MenuFlyoutSeparator());
        var clear = new MenuFlyoutItem
        {
            Text = "Clear Menu",
            IsEnabled = _window.Manager.RecentWorkspaces.Paths.Count > 0,
        };
        clear.Click += (_, _) => _window.Manager.ClearRecentWorkspaces();
        _recentWorkspacesMenu.Items.Add(clear);
    }

    /// <summary>A menu item that runs <paramref name="command"/> (or <paramref name="click"/> when given); it only
    /// shows the command's shortcut, which <see cref="Accelerators"/> registers once on the window's root (so it never
    /// runs twice).</summary>
    private MenuFlyoutItem Item(string text, AppCommand command, Action? click = null)
    {
        var item = new MenuFlyoutItem { Text = text, KeyboardAcceleratorTextOverride = Accelerators.ShortcutText(command) };
        item.Click += (_, _) =>
        {
            if (click is not null)
                click();
            else
                Accelerators.Run(command, _window);
        };
        return item;
    }

    /// <summary>
    /// View › Show / Hide Terminal: toggles once the app menu has closed. Closing the menu hands the keyboard focus back
    /// to its opener (the logo button), which took it from a terminal focused in the click itself, so typing never
    /// reached the shell. Run after <see cref="FlyoutBase.Closed"/> (one queued tick later), the open's focus request
    /// lands after that hand-back. Runs at once when the menu is not open (an automation invoke).
    /// </summary>
    private void ToggleTerminalAfterMenu()
    {
        if (!AppMenu.IsOpen)
        {
            Accelerators.Run(AppCommand.ToggleTerminal, _window);
            return;
        }

        if (_terminalAfterMenu)
            return;
        _terminalAfterMenu = true;
        AppMenu.Closed += OnMenuClosed;

        void OnMenuClosed(object? sender, object e)
        {
            AppMenu.Closed -= OnMenuClosed;
            DispatcherQueue.TryEnqueue(() =>
            {
                _terminalAfterMenu = false;
                Accelerators.Run(AppCommand.ToggleTerminal, _window);
            });
        }
    }

    /// <summary>Window: Maximize or Restore (the Mac's Zoom), then the open windows, this one checked; a pick brings
    /// that window forward. Filled each time the menu opens.</summary>
    private void FillWindowMenu()
    {
        _windowMenu.Items.Clear();
        bool maximized = _window.AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized };
        var zoom = new MenuFlyoutItem { Text = maximized ? "Restore" : "Maximize" };
        zoom.Click += (_, _) =>
        {
            if (_window.AppWindow.Presenter is not OverlappedPresenter presenter)
                return;
            if (presenter.State == OverlappedPresenterState.Maximized)
                presenter.Restore();
            else
                presenter.Maximize();
        };
        _windowMenu.Items.Add(zoom);
        _windowMenu.Items.Add(new MenuFlyoutSeparator());

        foreach (MainWindow window in _window.Manager.Windows)
        {
            var item = new ToggleMenuFlyoutItem { Text = window.MenuTitle, IsChecked = window == _window };
            item.Click += (_, _) => _window.Manager.Show(window);
            _windowMenu.Items.Add(item);
        }
    }

    // A lone Alt press opens the app menu on its release, as a menu bar would; Alt with another key or a click (Alt+Tab,
    // Alt+F4, a shortcut), AltGr (Ctrl+Alt), or Alt pressed with Shift (the input-language switch) or Windows held
    // does not. Nor does a lone Alt while a terminal page has the focus (TerminalWebView.HasFocus): the shell keeps it.

    private void OnPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!IsAlt(e.Key) || TerminalWebView.HasFocus(XamlRoot))
        {
            _altAlone = false;
            return;
        }

        if (!e.KeyStatus.WasKeyDown)
        {
            _altAlone = !IsDown(VirtualKey.Control) && !IsDown(VirtualKey.Shift) && !IsDown(VirtualKey.LeftWindows)
                && !IsDown(VirtualKey.RightWindows);
        }
    }

    private static bool IsDown(VirtualKey key) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

    private void OnPreviewKeyUp(object sender, KeyRoutedEventArgs e)
    {
        if (!IsAlt(e.Key) || !_altAlone)
            return;
        _altAlone = false;
        if (TerminalWebView.HasFocus(XamlRoot))
            return;
        e.Handled = true;
        OpenAppMenu();
    }

    private static bool IsAlt(VirtualKey key) => key is VirtualKey.Menu or VirtualKey.LeftMenu or VirtualKey.RightMenu;
}
