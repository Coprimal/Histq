using Histq.App.Graph;
using Histq.App.Repo;
using Histq.App.Shell.Dialogs;
using Histq.App.Sidebar;
using Histq.App.Support;
using Histq.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Histq.App.Shell;

/// <summary>
/// The command bar at the top of the sheet (design header-and-tab-row.md §1.3, ported from App/Window/HeaderToolbar.swift
/// at 6fa6d40): the repo dropdown (the selected tab's folder name, "Histq" on a Welcome tab; its menu lists the window's
/// repo tabs, the recent repos not open here and Open…), the Row Height capsule (the graphs' row density, as on the
/// Mac) and the workspace dropdown (workspace windows only, with its
/// read-only or not-saved warning; its menu has the workspace commands and the other recent workspaces), the History
/// capsule (Undo and Redo of the selected tab's journal, HeaderToolbar.swift 538-543 at 52c12c9) and the Stash and Pop
/// capsule (RepoActionBar.swift 237-245), and the branch dropdown after the repo's (<see cref="BranchPicker"/>: the
/// current branch, a picker of the local and remote branches whose pick, <see cref="BranchPicker.BranchPicked"/>, is
/// checked out in the followed tab). The profile chip and the other action capsules are absent until the milestone that
/// implements each action. A ToolBar named "Command bar" in UI Automation.
/// <para>
/// The action buttons follow the selected tab's session (<see cref="MainWindow.SelectedSessionChanged"/>): its writes
/// starting and ending, its journal's titles, its data (the status and the stashes), and a dialog coming up or leaving
/// this window (<see cref="DialogGate.Changed"/>: Undo and Redo are off while one is up). A click turns its button off
/// in the same frame (the session marks the write running before it goes off the UI thread).
/// </para>
/// </summary>
public sealed partial class CommandBar : UserControl
{
    /// <summary>The workspace label shows at most this many characters of the name (an ellipsis included).</summary>
    private const int WorkspaceNameLimit = 12;

    private const string WorkspaceGlyph = "";
    private const string WarningGlyph = "";

    private MainWindow _window = null!;

    private readonly BranchPicker _branch;

    /// <summary>The selected tab's session the action buttons follow; null for a Welcome or missing repo tab.</summary>
    private RepoTabSession? _session;

    /// <summary>This bar's window root while loaded: <see cref="DialogGate.Changed"/> may come from another window's
    /// thread, where reading <see cref="UIElement.XamlRoot"/> would throw, so the field is compared.</summary>
    private XamlRoot? _root;

    /// <summary>The selected tab's folder the repo dropdown shows now, so it is only written when it changes.</summary>
    private string? _repoPath;
    private bool _repoShown;

    /// <summary>What the workspace label shows now, so it is only written when it changes.</summary>
    private (string Text, string ToolTip, bool IsWarning)? _workspaceShown;

    public CommandBar()
    {
        InitializeComponent();
        _branch = new BranchPicker(BranchButton, BranchTitle, BranchTip, BranchIcon);
        RepoMenu.Opening += (_, _) => FillRepoMenu();
        WorkspaceMenu.Opening += (_, _) => FillWorkspaceMenu();
        RowHeightMenu.Opening += (_, _) => FillRowHeightMenu();
        UndoButton.Click += (_, _) => Accelerators.Run(AppCommand.Undo, _window);
        RedoButton.Click += (_, _) => Accelerators.Run(AppCommand.Redo, _window);
        StashButton.Click += (_, _) => _ = _session?.StashAllAsync();
        PopButton.Click += (_, _) => _ = _session?.PopNewestStashAsync();
        Loaded += (_, _) =>
        {
            _root = XamlRoot;
            DialogGate.Changed -= OnDialogChanged;
            DialogGate.Changed += OnDialogChanged;
            UpdateActions();
        };
        Unloaded += (_, _) => StopDialogs();
    }

    /// <summary>Row Height ▾: Compact, Regular, Comfortable, the current one checked; a pick sets rowDensity for every
    /// graph at once (HeaderToolbar.rowHeightEntries).</summary>
    private void FillRowHeightMenu()
    {
        RowHeightMenu.Items.Clear();
        string current = _window.Manager.GraphLook.RowDensity;
        foreach (string density in new[] { "compact", "regular", "comfortable" })
        {
            var item = new ToggleMenuFlyoutItem
            {
                Text = char.ToUpperInvariant(density[0]) + density[1..],
                IsChecked = string.Equals(density, current, StringComparison.Ordinal),
            };
            item.Click += (_, _) => _window.Manager.SetRowDensity(density);
            RowHeightMenu.Items.Add(item);
        }
    }

    internal void Attach(MainWindow window)
    {
        _window = window;
        _branch.BranchPicked += OnBranchPicked;
        window.SelectedSessionChanged += Follow;
        // The static gate must not keep a closed window's bar (Unloaded may not come then).
        window.Closed += (_, _) => StopDialogs();
        Follow(window.SelectedSession);
    }

    /// <summary>The action buttons follow <paramref name="session"/> (the selected tab's) from now.</summary>
    private void Follow(RepoTabSession? session)
    {
        if (ReferenceEquals(session, _session))
            return;
        if (_session is { } old)
        {
            old.HistoryChanged -= UpdateActions;
            old.WritesChanged -= UpdateActions;
            old.Loaded -= OnSessionLoaded;
        }

        _session = session;
        if (session is not null)
        {
            session.HistoryChanged += UpdateActions;
            session.WritesChanged += UpdateActions;
            session.Loaded += OnSessionLoaded;
        }

        UpdateActions();
    }

    private void OnSessionLoaded(GraphData data) => UpdateActions();

    /// <summary>A branch picked in the branch dropdown: the followed session checks it out through the checkout flow
    /// (its questions in this window).</summary>
    private void OnBranchPicked(string refName)
    {
        if (_session is { } session)
            _ = CheckoutFlow.RunAsync(session, XamlRoot, _window.Manager, refName);
    }

    /// <summary>A dialog came up in or left a window: this bar's buttons, when it is this window. Any thread.</summary>
    private void OnDialogChanged(XamlRoot root)
    {
        if (_root is { } own && ReferenceEquals(root, own))
            UpdateActions();
    }

    private void StopDialogs()
    {
        DialogGate.Changed -= OnDialogChanged;
        _root = null;
    }

    /// <summary>
    /// The branch dropdown (<see cref="BranchPicker.Update"/>), then Undo, Redo, Stash and Pop from the followed session: History from <see cref="RepoTabSession.Availability"/> (off
    /// while a write runs or a dialog is up here; the tooltip names the step or says why not); Stash while the status
    /// has changes, Pop while a stash exists, both off while a stash write's data is not handed out yet
    /// (<see cref="RepoTabSession.StashesStale"/>) and each while its own write runs (HeaderToolbar.swift ToolbarAction at
    /// 52c12c9: "Stash every change", "Pop stash@{0}: message", "No stash to pop"). Without a session all are off.
    /// </summary>
    private void UpdateActions()
    {
        RepoTabSession? session = _session;
        XamlRoot? root = _root;
        _branch.Update(session);
        foreach (var (button, tip, redo) in new[] { (UndoButton, UndoTip, false), (RedoButton, RedoTip, true) })
        {
            string verb = redo ? "Redo" : "Undo";
            HistoryAvailability availability = session is not null && root is not null
                ? session.Availability(redo, root)
                : new HistoryAvailability(false, verb);
            button.IsEnabled = availability.IsEnabled;
            SetTip(button, tip, availability.ToolTip);
        }

        // Until a stash write's data is handed out, the status and the newest stash may be older than it.
        bool stale = session?.StashesStale == true;
        bool stashing = stale || session?.IsBusy(new WriteKey(WriteAction.Stash)) == true;
        StashButton.IsEnabled = !stashing && session?.ShownStatus is { Entries.Count: > 0 };
        SetTip(StashButton, StashTip,
            session is null ? "Stash" : stashing ? "Stash: running…" : "Stash every change");

        bool popping = stale || session?.IsBusy(new WriteKey(WriteAction.Pop)) == true;
        Stash? newest = session?.NewestStash;
        PopButton.IsEnabled = !popping && newest is not null;
        SetTip(PopButton, PopTip,
            session is null ? "Pop"
            : popping ? "Pop: running…"
            : newest is null ? "No stash to pop"
            : $"Pop {newest.Selector}: {DisplayText.Sanitize(newest.Message)}");
    }

    /// <summary>The tooltip on the button's hit-testable wrapper (a greyed button shows none) and the button's help
    /// text in UI Automation, written only when it changed.</summary>
    internal static void SetTip(Button button, Border tip, string text)
    {
        if (ToolTipService.GetToolTip(tip) is string shown && string.Equals(shown, text, StringComparison.Ordinal))
            return;
        ToolTipService.SetToolTip(tip, text);
        AutomationProperties.SetHelpText(button, text);
    }

    /// <summary>Brings the repo dropdown in line with the selected tab: its folder's name (never the tab's alias, which
    /// only shortens the tab itself) and its path as tooltip.</summary>
    internal void Update()
    {
        WindowTabs tabs = _window.Tabs;
        string? path = tabs.SelectedIndex is { } index ? tabs.Tabs[index].Path : null;
        if (_repoShown && string.Equals(path, _repoPath, StringComparison.Ordinal))
            return;
        _repoShown = true;
        _repoPath = path;
        RepoTitle.Text = path is null ? "Histq" : DisplayText.Sanitize(PathFlavor.Host.LastComponent(path));
        ToolTipService.SetToolTip(RepoButton, path is null ? "Switch repository" : DisplayText.Sanitize(path));
    }

    /// <summary>
    /// The workspace label from the window's workspace (its name, path, read-only flag and last write's error);
    /// collapsed for null (a window that is not a workspace's). A read-only file or a failed write turns it into a
    /// warning (the orange triangle) and the tooltip says why.
    /// </summary>
    internal void ShowWorkspace(WorkspaceDocument? workspace)
    {
        if (workspace is null)
        {
            _workspaceShown = null;
            WorkspaceLabel.Visibility = Visibility.Collapsed;
            return;
        }

        string name = DisplayText.Sanitize(workspace.Name, WorkspaceNameLimit);
        string path = DisplayText.Sanitize(workspace.FilePath);
        string reason = workspace.WriteError is { } error ? DisplayText.Sanitize(error) : "the file could not be written";
        (string Text, string ToolTip, bool IsWarning) shown = workspace.IsReadOnly
            ? (name,
                $"{path}\nRead-only: made by a newer Histq, so changes to this workspace are not saved. "
                    + "Save Workspace As… makes a copy this version saves.",
                true)
            : workspace.WriteFailed
                ? (name, $"{path}\nNot saved: {reason}\nChanges to this workspace are not saved until a write succeeds.", true)
                : (name, path, false);
        if (_workspaceShown != shown)
        {
            _workspaceShown = shown;
            WorkspaceText.Text = shown.Text;
            ToolTipService.SetToolTip(WorkspaceLabel, shown.ToolTip);
            AutomationProperties.SetHelpText(WorkspaceLabel, shown.ToolTip);
            WorkspaceIcon.Glyph = shown.IsWarning ? WarningGlyph : WorkspaceGlyph;
            if (shown.IsWarning)
                WorkspaceIcon.Foreground = (Brush)Resources["WorkspaceWarningBrush"];
            else
                WorkspaceIcon.ClearValue(IconElement.ForegroundProperty);
            string state = workspace.IsReadOnly ? ", read-only" : workspace.WriteFailed ? ", not saved" : string.Empty;
            AutomationProperties.SetName(WorkspaceLabel, $"Workspace {shown.Text}{state}");
        }

        WorkspaceLabel.Visibility = Visibility.Visible;
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new CommandBarAutomationPeer(this);

    /// <summary>
    /// The repo menu, built as it opens: the window's repo tabs (the selected one checked; a pick selects that tab at
    /// once, as a click on it does), the recent repos not open here (a pick opens it), then Open… and, on a repo tab,
    /// Show Reflog (disabled until its first rows). Listing compares paths as strings only, so a UNC entry is never
    /// probed until it is picked.
    /// </summary>
    private void FillRepoMenu()
    {
        RepoMenu.Items.Clear();
        WindowTabs tabs = _window.Tabs;
        PathFlavor flavor = PathFlavor.Host;

        var open = new HashSet<string>(flavor.KeyComparer);
        foreach (WindowTabs.Tab tab in tabs.Tabs)
        {
            if (tab.Path is not { } path)
                continue;
            open.Add(flavor.Standardized(path));
            Guid id = tab.Id;
            var item = new ToggleMenuFlyoutItem
            {
                Text = DisplayText.Sanitize(flavor.LastComponent(path)),
                IsChecked = id == tabs.SelectedTabId,
            };
            ToolTipService.SetToolTip(item, DisplayText.Sanitize(path));
            item.Click += (_, _) => _window.Apply(model => model.SelectTab(id));
            RepoMenu.Items.Add(item);
        }

        var recent = _window.Manager.RecentRepos.Paths.Where(path => !open.Contains(flavor.Standardized(path))).ToList();
        if (recent.Count > 0)
        {
            AddSeparator();
            RepoMenu.Items.Add(new MenuFlyoutItem { Text = "Recent", IsEnabled = false });
            foreach (string path in recent)
            {
                var item = new MenuFlyoutItem { Text = DisplayText.Sanitize(flavor.LastComponent(path)) };
                ToolTipService.SetToolTip(item, DisplayText.Sanitize(path));
                item.Click += (_, _) => _window.Manager.OpenRepo(_window, path);
                RepoMenu.Items.Add(item);
            }
        }

        AddSeparator();
        var openItem = new MenuFlyoutItem { Text = "Open…", KeyboardAcceleratorTextOverride = "Ctrl+O" };
        openItem.Click += (_, _) => _window.Manager.ChooseFolder(_window);
        RepoMenu.Items.Add(openItem);

        // The repository's own actions (RepoMenus.repository at 52c12c9), for a repo tab: disabled until its first rows.
        if (_window.SelectedSession is not { } session)
            return;
        AddSeparator();
        MenuFlyoutItem reflog = Plain("Show Reflog", () => session.SelectTool(new RepoTool.Reflog()));
        reflog.IsEnabled = session.HasRows;
        RepoMenu.Items.Add(reflog);
    }

    /// <summary>
    /// The workspace menu, built as it opens (HeaderToolbar.swift workspaceEntries): Show in Explorer, Save Workspace
    /// As…, Close Workspace, the recent workspaces other than this one (a pick opens it, or brings it forward), then New
    /// Workspace and Open Workspace…. Listing compares the keys as strings only, never checking the disk.
    /// </summary>
    private void FillWorkspaceMenu()
    {
        WorkspaceMenu.Items.Clear();
        if (_window.Workspace is not { } workspace)
            return;
        WindowManager manager = _window.Manager;
        WorkspaceMenu.Items.Add(Plain("Show in Explorer",
            () => ExplorerReveal.Show(_window, "Show in Explorer", workspace.FilePath, "The workspace file is gone.")));
        WorkspaceMenu.Items.Add(Plain("Save Workspace As…", () => manager.SaveWorkspaceAs(_window)));
        WorkspaceMenu.Items.Add(Plain("Close Workspace", () => manager.CloseWorkspace(_window)));

        PathFlavor flavor = PathFlavor.Host;
        var recent = manager.RecentWorkspaces.Paths.Where(path => !flavor.KeysEqual(path, workspace.Key)).ToList();
        if (recent.Count > 0)
        {
            WorkspaceMenu.Items.Add(new MenuFlyoutSeparator());
            WorkspaceMenu.Items.Add(new MenuFlyoutItem { Text = "Recent", IsEnabled = false });
            foreach (string path in recent)
            {
                MenuFlyoutItem item = Plain(
                    DisplayText.Sanitize(Path.GetFileNameWithoutExtension(flavor.LastComponent(path))),
                    () => manager.OpenWorkspace(path, _window));
                ToolTipService.SetToolTip(item, DisplayText.Sanitize(path));
                WorkspaceMenu.Items.Add(item);
            }
        }

        WorkspaceMenu.Items.Add(new MenuFlyoutSeparator());
        WorkspaceMenu.Items.Add(Plain("New Workspace", () => manager.NewWorkspace(_window)));
        WorkspaceMenu.Items.Add(Plain("Open Workspace…", () => manager.ChooseWorkspace(_window)));
    }

    /// <summary>A menu item that runs <paramref name="action"/>.</summary>
    private static MenuFlyoutItem Plain(string text, Action action)
    {
        var item = new MenuFlyoutItem { Text = text };
        item.Click += (_, _) => action();
        return item;
    }

    /// <summary>A separator, unless the menu is still empty.</summary>
    private void AddSeparator()
    {
        if (RepoMenu.Items.Count > 0)
            RepoMenu.Items.Add(new MenuFlyoutSeparator());
    }
}

/// <summary>The command bar in UI Automation: a ToolBar named "Command bar", so vmpal_tree finds it.</summary>
internal sealed partial class CommandBarAutomationPeer(CommandBar owner) : FrameworkElementAutomationPeer(owner)
{
    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.ToolBar;

    protected override string GetClassNameCore() => nameof(CommandBar);

    protected override string GetNameCore() => "Command bar";

    protected override bool IsControlElementCore() => true;
}
