using Histq.App.Repo;
using Histq.App.Shell.Dialogs;
using Histq.App.Shell.Tabs;
using Histq.App.Terminal;
using Histq.App.Updates;
using Histq.Core;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using Windows.UI.Core;

namespace Histq.App.Shell;

/// <summary>
/// The window's title bar (design header-and-tab-row.md §1, ported from the logo of App/Window/HeaderToolbar.swift and
/// the main menu of App/HistqApp.swift at 6fa6d40 and d4ecc67): the logo, which opens the app menu (File with the
/// workspace items, Edit, View, Repository, Window, Help; Windows has no menu bar), the tab strip
/// (<see cref="Tabs.TabStrip"/>), a free drag area and the caption buttons' inset. Only the logo and the strip's items
/// are Passthrough (<see cref="TitleBarRegions"/>); the rest is caption. The menu holds the items whose action works in
/// this build, and greyed ones for the commands whose page comes later; Mac-only items (Hide, Hide Others, Minimize,
/// Merge All Windows) are left out; the Mac's Customize Toolbar… is View › Customize Command Bar…. Its shortcuts
/// (<see cref="Accelerators"/>, the live keys of <see cref="ShortcutStore"/>, Ctrl for Cmd) work with the menu closed,
/// and a lone Alt press or F10 opens it. While a tab press is held (a drag) the Passthrough regions stay as they are.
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
    private MenuFlyoutItem _applyPatchItem = null!;
    private MenuFlyoutItem _applyClipboardItem = null!;

    /// <summary>View › Zoom In and Zoom Out: greyed at either end of the code font sizes (M11 task 8.5).</summary>
    private MenuFlyoutItem _zoomInItem = null!;
    private MenuFlyoutItem _zoomOutItem = null!;
    private MenuFlyoutItem _showInExplorerItem = null!;
    private MenuFlyoutItem _fileHistoryItem = null!;
    private MenuFlyoutItem _openInTerminalItem = null!;
    private MenuFlyoutItem _customizeItem = null!;
    private MenuFlyoutItem _updatesItem = null!;

    /// <summary>The app menu's items for a command, whose shortcut text follows the live keys
    /// (<see cref="ShowShortcuts"/>).</summary>
    private readonly List<(MenuFlyoutItem Item, ShortcutCommand Command)> _keyed = [];

    /// <summary>The Repository menu's command bar commands, enabled as their buttons as the menu opens.</summary>
    private readonly List<(MenuFlyoutItem Item, ShortcutCommand Command)> _repoItems = [];

    /// <summary>A clicked Clone…, Apply Patch…, Command Palette…, File History…, Find…, Customize Command Bar… or About
    /// Histq, run one tick after the menu has closed: closing it hands the keyboard focus back to the logo, after which a
    /// dialog, a picker, the palette's or the file search's field or the find bar takes it.</summary>
    private Action? _afterMenu;

    /// <summary>Alt went down with no other key or click since: its release opens the app menu.</summary>
    private bool _altAlone;

    /// <summary>The tabs show in the vertical panel: the bar holds only the logo, a drag area and the caption buttons.
    /// </summary>
    private bool _tabsOnLeft;

    /// <summary>The bar takes no clicks but the caption buttons' (<see cref="BlocksInput"/>).</summary>
    private bool _blocksInput;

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
            () => _blocksInput ? [] : _tabsOnLeft ? [LogoButton] : Strip.InteractiveElements().Prepend(LogoButton),
            element => ReferenceEquals(element, LogoButton) ? null : Strip.ClipOf(element));
        Strip.Attach(window);
        Strip.GeometryChanged += (_, _) => Regions.Refresh();
        Strip.PressHeldChanged += (_, held) => Regions.Frozen = held;
        // A flyout anchored in the row (group, archive, closed groups, All Tabs) closed: the rects are set again.
        Strip.FlyoutClosed += (_, _) => Regions.RefreshAll();

        BuildAppMenu();
        // The app's one store outlives the window.
        window.Manager.Shortcuts.Changed += ShowShortcuts;
        window.Closed += (_, _) => window.Manager.Shortcuts.Changed -= ShowShortcuts;
        Accelerators.Register(keyScope, window, OpenAppMenu);
        keyScope.KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
        // The lone-Alt tracker sees every key down, also one Accelerators' root handler (added above) has handled: a
        // bound Alt chord (a custom Alt+F5) has its second key marked handled there, and a handler added with += is
        // skipped for a handled routed event (only AddHandler's handledEventsToo runs then; read from the AddHandler
        // contract, not checked against the WinUI docs here). Missing that key would leave _altAlone set, and the Alt
        // release would open the app menu. Done here, not in Accelerators, which would have to know the title bar.
        keyScope.AddHandler(PreviewKeyDownEvent, new KeyEventHandler(OnPreviewKeyDown), true);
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

    /// <summary>
    /// While true (the onboarding's card shows over the window) the bar has no Passthrough rects: the logo and the tab
    /// strip take no clicks, only the caption buttons and the bar's drag stay live. Set back to false, the rects are
    /// set again at once.
    /// </summary>
    internal bool BlocksInput
    {
        get => _blocksInput;
        set
        {
            if (_blocksInput == value)
                return;
            _blocksInput = value;
            Regions?.RefreshAll();
        }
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
    /// The app menu (HistqApp.swift makeMainMenu at d4ecc67; Hide and Hide Others dropped): File has New Window, New Tab,
    /// Open…, Clone…, Apply Patch… and Apply Patch from Clipboard (a repo tab whose rows are in, no operation running),
    /// Command Palette… (<see cref="Palette.CommandPalette"/>), the workspace items (New Workspace, Open Workspace…, Recent
    /// Workspaces ›, Save Workspace As…, Close Workspace; WorkspaceCommands.cs), Save (the editor's, while its Edit tab
    /// shows), Close Tab, Reopen Closed Tab, Select Next / Previous Tab and Select Tab › 1–9 (the Mac hides those nine
    /// rows; their keys work either way), Close Window and Exit (the app menu's Quit). Edit has Undo and Redo
    /// (HistqApp.swift 1799-1800 at 52c12c9: the selected tab's operation journal, named after its next entry) and
    /// Find…. View has Show Terminal (Hide Terminal while the selected tab's started drawer shows; HistqApp.swift
    /// 1911-1915 and 2014 at ee39bcc), the layout items (Hide / Show Sidebar and Detail, Move Tabs to the Left or Top,
    /// Classic, Stacked, Columns, Focus, Reset Layout), Zoom In, Zoom Out and Actual Size (the code font size) and
    /// Customize Command Bar… (<see cref="CustomizeCommandBarDialog"/>).
    /// While the window's onboarding runs, what it refuses is greyed (<see cref="GreyRefused"/>).
    /// Repository has Fetch All, Pull, Push, Stash and Pop Stash (as the command bar's buttons), File History… (the file
    /// search, <see cref="Palette.FileSearchModal"/>; with a repo tab), Open in Terminal (<see cref="ExternalTerminal"/>) and
    /// Show in Explorer (both with a repo tab); Window has Maximize / Restore (Zoom) and the open windows;
    /// Help has Check for Updates… / Install Update and Relaunch (<see cref="UpdateService.MenuTitle"/>;
    /// greyed with "Updates are off in this build." while updates are off), Keyboard Shortcuts (Settings › Keyboard
    /// Shortcuts), Show Onboarding… (app-wide, <see cref="Accelerators.Run(ShortcutCommand, MainWindow)"/>) and About
    /// Histq (<see cref="AboutDialog"/>). Every
    /// item of a command shows its live key (<see cref="ShowShortcuts"/>).
    /// </summary>
    private void BuildAppMenu()
    {
        AppMenu.Closed += (_, _) =>
        {
            if (_afterMenu is not { } action)
                return;
            _afterMenu = null;
            DispatcherQueue.TryEnqueue(() => action());
        };
        var file = new MenuFlyoutSubItem { Text = "File" };
        file.Items.Add(Keyed(ShortcutCommand.NewWindow));
        file.Items.Add(Keyed(ShortcutCommand.NewTab));
        file.Items.Add(Keyed(ShortcutCommand.Open));
        file.Items.Add(Keyed(ShortcutCommand.Clone, afterMenu: true));
        _applyPatchItem = Keyed(ShortcutCommand.ApplyPatch, afterMenu: true);
        file.Items.Add(_applyPatchItem);
        _applyClipboardItem = Keyed(ShortcutCommand.ApplyClipboardPatch, afterMenu: true);
        file.Items.Add(_applyClipboardItem);
        file.Items.Add(Keyed(ShortcutCommand.CommandPalette, afterMenu: true));
        file.Items.Add(new MenuFlyoutSeparator());
        file.Items.Add(Keyed(ShortcutCommand.NewWorkspace));
        file.Items.Add(Keyed(ShortcutCommand.OpenWorkspace));
        _recentWorkspacesMenu = new MenuFlyoutSubItem { Text = "Recent Workspaces" };
        file.Items.Add(_recentWorkspacesMenu);
        file.Items.Add(Keyed(ShortcutCommand.SaveWorkspaceAs));
        _closeWorkspaceItem = Keyed(ShortcutCommand.CloseWorkspace);
        file.Items.Add(_closeWorkspaceItem);
        file.Items.Add(new MenuFlyoutSeparator());
        file.Items.Add(Keyed(ShortcutCommand.Save));
        file.Items.Add(new MenuFlyoutSeparator());
        file.Items.Add(Keyed(ShortcutCommand.CloseTab));
        _reopenItem = Keyed(ShortcutCommand.ReopenClosedTab);
        file.Items.Add(_reopenItem);
        file.Items.Add(new MenuFlyoutSeparator());
        file.Items.Add(Keyed(ShortcutCommand.NextTab));
        file.Items.Add(Keyed(ShortcutCommand.PreviousTab));
        var numbered = new MenuFlyoutSubItem { Text = "Select Tab" };
        for (ShortcutCommand command = ShortcutCommand.Tab1; command <= ShortcutCommand.Tab9; command++)
            numbered.Items.Add(Keyed(command, text: command == ShortcutCommand.Tab9 ? "Last Tab" : command.Id[3..]));
        file.Items.Add(numbered);
        file.Items.Add(new MenuFlyoutSeparator());
        file.Items.Add(Keyed(ShortcutCommand.CloseWindow));
        file.Items.Add(new MenuFlyoutSeparator());
        file.Items.Add(Item("Exit", AppCommand.Exit));

        var edit = new MenuFlyoutSubItem { Text = "Edit" };
        _undoItem = Item("Undo", AppCommand.Undo);
        _redoItem = Item("Redo", AppCommand.Redo);
        edit.Items.Add(_undoItem);
        edit.Items.Add(_redoItem);
        edit.Items.Add(new MenuFlyoutSeparator());
        edit.Items.Add(Keyed(ShortcutCommand.Find, afterMenu: true));

        var view = new MenuFlyoutSubItem { Text = "View" };
        _terminalItem = Keyed(ShortcutCommand.ToggleTerminal, "Show Terminal", ToggleTerminalAfterMenu);
        view.Items.Add(_terminalItem);
        _sidebarItem = Keyed(ShortcutCommand.ToggleSidebar, "Hide Sidebar");
        view.Items.Add(_sidebarItem);
        _detailItem = Keyed(ShortcutCommand.ToggleDetail, "Hide Detail");
        view.Items.Add(_detailItem);
        _tabPositionItem = Keyed(ShortcutCommand.ToggleTabPosition, TabPositionTitle());
        view.Items.Add(_tabPositionItem);
        view.Items.Add(new MenuFlyoutSeparator());
        foreach ((LayoutPreset preset, ShortcutCommand command) in new[]
                 {
                     (LayoutPreset.Classic, ShortcutCommand.LayoutClassic),
                     (LayoutPreset.Stacked, ShortcutCommand.LayoutStacked),
                     (LayoutPreset.Columns, ShortcutCommand.LayoutColumns),
                     (LayoutPreset.Focus, ShortcutCommand.LayoutFocus),
                 })
        {
            var item = new RadioMenuFlyoutItem { Text = preset.ToString(), GroupName = "LayoutPreset" };
            item.Click += (_, _) => _window.Manager.SetLayoutPreset(preset);
            _presetItems.Add((item, preset));
            _keyed.Add((item, command));
            view.Items.Add(item);
        }

        view.Items.Add(Keyed(ShortcutCommand.ResetLayout));
        view.Items.Add(new MenuFlyoutSeparator());
        _zoomInItem = Keyed(ShortcutCommand.ZoomIn);
        view.Items.Add(_zoomInItem);
        _zoomOutItem = Keyed(ShortcutCommand.ZoomOut);
        view.Items.Add(_zoomOutItem);
        view.Items.Add(Keyed(ShortcutCommand.ActualSize));
        view.Items.Add(new MenuFlyoutSeparator());
        _customizeItem = AfterMenu("Customize Command Bar…",
            () => _ = CustomizeCommandBarDialog.OpenAsync(XamlRoot, _window.Manager));
        view.Items.Add(_customizeItem);

        var repository = new MenuFlyoutSubItem { Text = "Repository" };
        foreach (ShortcutCommand command in new[]
                 {
                     ShortcutCommand.FetchAll, ShortcutCommand.Pull, ShortcutCommand.Push, ShortcutCommand.Stash,
                     ShortcutCommand.PopStash,
                 })
        {
            MenuFlyoutItem item = Keyed(command);
            _repoItems.Add((item, command));
            repository.Items.Add(item);
        }

        repository.Items.Add(new MenuFlyoutSeparator());
        _fileHistoryItem = Keyed(ShortcutCommand.FileHistory, afterMenu: true);
        repository.Items.Add(_fileHistoryItem);
        _openInTerminalItem = Keyed(ShortcutCommand.OpenInTerminal);
        repository.Items.Add(_openInTerminalItem);
        repository.Items.Add(new MenuFlyoutSeparator());
        _showInExplorerItem = Keyed(ShortcutCommand.ShowInFinder);
        repository.Items.Add(_showInExplorerItem);

        _windowMenu = new MenuFlyoutSubItem { Text = "Window" };
        var help = new MenuFlyoutSubItem { Text = "Help" };
        _updatesItem = Keyed(ShortcutCommand.CheckForUpdates);
        help.Items.Add(_updatesItem);
        help.Items.Add(Keyed(ShortcutCommand.KeyboardShortcuts, afterMenu: true));
        help.Items.Add(Keyed(ShortcutCommand.ShowOnboarding, afterMenu: true));
        help.Items.Add(AfterMenu("About Histq", () => _ = AboutDialog.OpenAsync(XamlRoot)));
        AppMenu.Items.Add(file);
        AppMenu.Items.Add(edit);
        AppMenu.Items.Add(view);
        AppMenu.Items.Add(repository);
        AppMenu.Items.Add(_windowMenu);
        AppMenu.Items.Add(help);
        ShowShortcuts();
        AppMenu.Opening += (_, _) =>
        {
            // Every command's item enabled first: the checks below grey some again, the onboarding's last.
            foreach ((MenuFlyoutItem item, _) in _keyed)
                item.IsEnabled = true;
            _reopenItem.IsEnabled = _window.Tabs.CanReopenClosedTab;
            _closeWorkspaceItem.IsEnabled = _window.Workspace is { IsClosing: false };
            _tabPositionItem.Text = TabPositionTitle();
            bool canApply = Accelerators.CanApplyPatch(_window.SelectedSession);
            _applyPatchItem.IsEnabled = _applyClipboardItem.IsEnabled = canApply;
            _showInExplorerItem.IsEnabled = _fileHistoryItem.IsEnabled = _openInTerminalItem.IsEnabled =
                _window.SelectedSession is not null;
            foreach ((MenuFlyoutItem item, ShortcutCommand command) in _repoItems)
                item.IsEnabled = _window.CommandBar.CanRunRepoCommand(command);
            // Nothing to zoom past either end of the sizes (HistqApp.swift zoomedCodeFontSize at d4ecc67).
            double size = _window.Manager.Preferences.Get<double>(PrefKey.CodeFontSize);
            _zoomInItem.IsEnabled = Settings.AppearancePane.CodeFontSizes.Any(listed => listed > size);
            _zoomOutItem.IsEnabled = Settings.AppearancePane.CodeFontSizes.Any(listed => listed < size);
            UpdateUpdatesItem();
            UpdateTerminalItem();
            UpdateLayoutItems();
            UpdateHistoryItems();
            FillRecentWorkspaces();
            FillWindowMenu();
            GreyRefused();
        };
    }

    /// <summary>Help's updater item as the menu opens (HistqApp.swift validateMenuItem at dc864cb): the updater's title,
    /// enabled while a check may start or a Ready update may install, the off tooltip (also its help text) while updates
    /// are off in this build.</summary>
    private void UpdateUpdatesItem()
    {
        UpdateService? updates = (Application.Current as App)?.Updates;
        string? tip = updates is { IsEnabled: true } ? null : UpdateService.OffTooltip;
        _updatesItem.Text = updates?.MenuTitle ?? "Check for Updates…";
        _updatesItem.IsEnabled = updates?.CanAct ?? false;
        ToolTipService.SetToolTip(_updatesItem, tip);
        AutomationProperties.SetHelpText(_updatesItem, tip ?? "");
    }

    /// <summary>
    /// What the window's onboarding refuses, greyed as the menu opens, its card and its tour alike (HistqApp.swift
    /// validateMenuItem with refusedWhileOnboarding at dc864cb): the items of the refused commands
    /// (<see cref="Accelerators.Refused(ShortcutCommand, MainWindow)"/>; the layout presets among them), Undo and Redo,
    /// Recent Workspaces and Customize Command Bar…. Close Window (which ends the onboarding), Save, Exit, the Window
    /// menu, Show Onboarding… and About Histq stay live; F10 and Alt still open the menu.
    /// </summary>
    private void GreyRefused()
    {
        bool live = !Accelerators.IsOnboarding(_window);
        _recentWorkspacesMenu.IsEnabled = _customizeItem.IsEnabled = live;
        if (live)
            return;
        foreach ((MenuFlyoutItem item, ShortcutCommand command) in _keyed)
        {
            if (Accelerators.Refused(command, _window))
                item.IsEnabled = false;
        }

        _undoItem.IsEnabled = _redoItem.IsEnabled = false;
    }

    /// <summary>Every command item's shortcut text from the live keys (none when the command has none): at build and
    /// on <see cref="ShortcutStore.Changed"/>. UI thread.</summary>
    private void ShowShortcuts()
    {
        ShortcutStore shortcuts = _window.Manager.Shortcuts;
        foreach ((MenuFlyoutItem item, ShortcutCommand command) in _keyed)
            item.KeyboardAcceleratorTextOverride = shortcuts.Display(command) ?? "";
    }

    /// <summary>A menu item of <paramref name="command"/> titled <paramref name="text"/> (else the command's title),
    /// running <paramref name="click"/> (else the command, <see cref="Accelerators.Run(ShortcutCommand, MainWindow)"/>;
    /// with <paramref name="afterMenu"/> once the menu has closed); its shortcut text follows the live keys, which
    /// <see cref="Accelerators"/> takes once on the window's root (so it never runs twice).</summary>
    private MenuFlyoutItem Keyed(ShortcutCommand command, string? text = null, Action? click = null, bool afterMenu = false)
    {
        var item = new MenuFlyoutItem { Text = text ?? command.Title };
        item.Click += (_, _) =>
        {
            if (click is not null)
                click();
            else if (afterMenu && AppMenu.IsOpen)
                _afterMenu = () => Accelerators.Run(command, _window);
            else
                Accelerators.Run(command, _window);
        };
        _keyed.Add((item, command));
        return item;
    }

    /// <summary>An item without a command that runs <paramref name="action"/> once the menu has closed (a dialog takes
    /// the keyboard focus then).</summary>
    private MenuFlyoutItem AfterMenu(string text, Action action)
    {
        var item = new MenuFlyoutItem { Text = text };
        item.Click += (_, _) =>
        {
            if (AppMenu.IsOpen)
                _afterMenu = action;
            else
                action();
        };
        return item;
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
        _sidebarItem.Text = manager.ShowSidebar ? "Hide Sidebar" : "Show Sidebar";
        _sidebarItem.IsEnabled = Accelerators.CanToggleSidebar(_window);
        _detailItem.Text = manager.ShowDetail ? "Hide Detail" : "Show Detail";
        _detailItem.IsEnabled = Accelerators.CanToggleDetail(_window);
    }

    /// <summary>The View menu's tab position item: where the tabs would go.</summary>
    private string TabPositionTitle() =>
        _window.TabPosition == TabPosition.Left ? "Move Tabs to the Top" : "Move Tabs to the Left";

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

    /// <summary>A menu item of a fixed key (Undo, Redo, Exit) that runs <paramref name="command"/>; it only shows the
    /// key, which <see cref="Accelerators"/> takes once on the window's root (so it never runs twice).</summary>
    private MenuFlyoutItem Item(string text, AppCommand command)
    {
        var item = new MenuFlyoutItem
        {
            Text = text,
            KeyboardAcceleratorTextOverride = Accelerators.ShortcutText(command),
        };
        item.Click += (_, _) => Accelerators.Run(command, _window);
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
            Accelerators.Run(ShortcutCommand.ToggleTerminal, _window);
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
                Accelerators.Run(ShortcutCommand.ToggleTerminal, _window);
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
