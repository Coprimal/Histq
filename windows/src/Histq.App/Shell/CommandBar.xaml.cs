using Histq.App.AI;
using Histq.App.AI.Chat;
using Histq.App.Graph;
using Histq.App.Onboarding;
using Histq.App.Repo;
using Histq.App.Shell.Dialogs;
using Histq.App.Shell.Tabs;
using Histq.App.Sidebar;
using Histq.App.Support;
using Histq.App.Terminal;
using Histq.App.Updates;
using Histq.Core;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace Histq.App.Shell;

/// <summary>
/// The command bar at the top of the sheet (design header-and-tab-row.md §1.3, ported from App/Window/HeaderToolbar.swift
/// at 6fa6d40): the repo dropdown (the selected tab's folder name, "Histq" on a Welcome tab; its menu lists the window's
/// repo tabs, the recent repos not open here, Open… and Settings…), the Row Height capsule (the graphs' row density,
/// as on the Mac) and the workspace dropdown (workspace windows only, with its
/// read-only or not-saved warning; its menu has the workspace commands and the other recent workspaces), the History
/// capsule (Undo and Redo of the selected tab's journal, HeaderToolbar.swift 538-543 at 52c12c9), the Sync capsule (Pull ▾,
/// Push ▾ and Fetch, HeaderToolbar.swift's syncGroup at 888c259) and the Stash and Pop capsule (RepoActionBar.swift
/// 237-245), and the branch dropdown after the repo's (<see cref="BranchPicker"/>: the
/// current branch, a picker of the local and remote branches whose pick, <see cref="BranchPicker.BranchPicked"/>, is
/// checked out in the followed tab), then the profile chip (HeaderToolbar.swift's profileItem: the selected tab's
/// profile, its picker <see cref="ProfilePicker"/>). The other action capsules are absent until the milestone that
/// implements each action. A ToolBar named "Command bar" in UI Automation.
/// <para>
/// The items follow View › Customize Command Bar… (<see cref="CommandBarItems"/>, ported from HeaderToolbar.swift's
/// toolbarDefaultItemIdentifiers and palette labels at d4ecc67; the dialog is <see cref="CustomizeCommandBarDialog"/>):
/// <see cref="Units"/> in the stored order, each on its own side (the leading dropdowns, then the trailing buttons), the
/// hidden ones left out of the row; a capsule's member hides alone and the capsule's ends round again. Every window's
/// bar follows a change at once (<see cref="WindowManager.PreferenceChanged"/>). The logo is the title bar's, fixed.
/// </para>
/// <para>
/// The Tools capsule holds AI Chat (HeaderToolbar.swift 67-68, 170-175, 548-549, 728-735 and 848-850 at ee39bcc): it
/// shows or hides the selected repo tab's chat card (<see cref="RepoTabSession.ToggleAIChat"/>, the Mac's
/// WindowModel.toggleAIChat) in the click's call, is greyed on a Welcome or missing repo tab and hidden while Settings ›
/// AI "Show AI features" is off (<see cref="AISetup.Changed"/>). Terminal after it (HeaderToolbar.swift 173 and 852-854
/// at ee39bcc) shows or hides the selected repo tab's terminal drawer (<see cref="ShortcutCommand.ToggleTerminal"/>) in the
/// click's call, checked while the drawer shows, greyed on a Welcome or missing repo tab. Command Palette and Settings
/// after them (HeaderToolbar.swift's searchItem and settingsItem at d4ecc67) open the palette and the Settings window.
/// Create Branch, before Stash (HeaderToolbar.swift's createBranchItem; RepoSession.createBranchAtHead at d4ecc67),
/// opens the Create Branch form at HEAD, enabled while HEAD is at a commit.
/// </para>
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

    /// <summary>The repo menu's items that run once it closed (Clone…, the Submodules submenu's): one for the menu's
    /// life, as <see cref="TabContextMenu.MenuActions"/> listens to its Closed.</summary>
    private readonly TabContextMenu.MenuActions _repoActions;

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

    /// <summary>What the profile chip shows now (null: hidden), so it is only written when it changes.</summary>
    private ProfileChip? _profileShown;
    private bool _profileUpdated;

    /// <summary>AI Chat's sparkles: a path, dimmed by hand while the button is greyed (a path's fill does not follow
    /// the button's disabled state).</summary>
    private readonly FrameworkElement _aiChatIcon;

    /// <summary>
    /// The command bar's units in the default order (HeaderToolbar.swift's toolbarDefaultItemIdentifiers at d4ecc67):
    /// each moves as one; a capsule's members (Undo / Redo, Sync, Branch) hide one by one. The leading ones stay before
    /// the free middle, the others after it. Titles are the Mac's palette labels.
    /// </summary>
    internal static IReadOnlyList<CommandBarUnit> Units { get; } =
    [
        new("Workspace", true, ("workspace", "Workspace")),
        new("Repository", true, ("repository", "Repository")),
        new("Branch", true, ("branch", "Branch")),
        new("Profile", true, ("profile", "Profile")),
        new("Undo / Redo", false, ("undo", "Undo"), ("redo", "Redo")),
        new("Sync", false, ("pull", "Pull"), ("push", "Push"), ("fetch", "Fetch")),
        new("Branch Actions", false, ("createBranch", "Create Branch"), ("stash", "Stash"), ("pop", "Pop")),
        new("Row Height", false, ("rowHeight", "Row Height")),
        new("AI Chat", false, ("aiChat", "AI Chat")),
        new("Terminal", false, ("terminal", "Terminal")),
        new("Command Palette", false, ("palette", "Command Palette")),
        new("Settings", false, ("settings", "Settings")),
    ];

    /// <summary>Each unit's element in the row, by its first item's id.</summary>
    private readonly Dictionary<string, FrameworkElement> _unitViews;

    /// <summary>A capsule member's elements (its tooltip wrapper, an arrow beside it) and its first and last buttons,
    /// whose outer corners round when it ends the capsule.</summary>
    private readonly Dictionary<string, (FrameworkElement[] Parts, ButtonBase First, ButtonBase Last)> _members;

    /// <summary>The stored items value the row shows now (null: not applied yet).</summary>
    private string? _itemsShown;

    public CommandBar()
    {
        InitializeComponent();
        _branch = new BranchPicker(BranchButton, BranchTitle, BranchTip, BranchIcon);
        _repoActions = new TabContextMenu.MenuActions(RepoMenu);
        RepoMenu.Opening += (_, _) => FillRepoMenu();
        WorkspaceMenu.Opening += (_, _) => FillWorkspaceMenu();
        ProfileMenu.Opening += (_, _) => FillProfileMenu();
        RowHeightMenu.Opening += (_, _) => FillRowHeightMenu();
        PullMenu.Opening += (_, _) => FillPullMenu();
        PushMenu.Opening += (_, _) => FillPushMenu();
        UndoButton.Click += (_, _) => Accelerators.Run(AppCommand.Undo, _window);
        RedoButton.Click += (_, _) => Accelerators.Run(AppCommand.Redo, _window);
        StashButton.Click += (_, _) => Stash();
        PopButton.Click += (_, _) => Pop();
        PullButton.Click += (_, _) => Pull();
        PushButton.Click += (_, _) => Push();
        FetchButton.Click += (_, _) => Fetch();
        _aiChatIcon = AIChatBubble.Sparkles(14, new SolidColorBrush(Colors.White));
        AIChatButton.Content = _aiChatIcon;
        // The card shows or hides in this call (the bubble's Changed handler), so in the click's frame.
        AIChatButton.Click += (_, _) => _session?.ToggleAIChat();
        // The drawer shows or hides in this call (WindowTerminals.StateChanged); the check follows its state, also when
        // nothing toggled.
        TerminalButton.Click += (_, _) =>
        {
            Accelerators.Run(ShortcutCommand.ToggleTerminal, _window);
            UpdateTerminal(_session);
        };
        CreateBranchIcon.Data = WorktreeHeadView.BranchGlyph(CreateBranchIcon.Width);
        CreateBranchButton.Click += (_, _) => _ = CreateBranchAtHeadAsync();
        PaletteButton.Click += (_, _) => Accelerators.Run(ShortcutCommand.CommandPalette, _window);
        SettingsButton.Click += (_, _) => _window.Manager.OpenSettings();
        _unitViews = new Dictionary<string, FrameworkElement>(StringComparer.Ordinal)
        {
            ["workspace"] = WorkspaceLabel, ["repository"] = RepoButton, ["branch"] = BranchTip,
            ["profile"] = ProfileButton, ["undo"] = HistoryGroup, ["pull"] = SyncGroup, ["createBranch"] = BranchGroup,
            ["rowHeight"] = RowHeightButton, ["aiChat"] = AIChatTip, ["terminal"] = TerminalTip,
            ["palette"] = PaletteTip, ["settings"] = SettingsTip,
        };
        _members = new Dictionary<string, (FrameworkElement[], ButtonBase, ButtonBase)>(StringComparer.Ordinal)
        {
            ["undo"] = ([UndoTip], UndoButton, UndoButton),
            ["redo"] = ([RedoTip], RedoButton, RedoButton),
            ["pull"] = ([PullTip, PullOptionsButton], PullButton, PullOptionsButton),
            ["push"] = ([PushTip, PushOptionsButton], PushButton, PushOptionsButton),
            ["fetch"] = ([FetchTip], FetchButton, FetchButton),
            ["createBranch"] = ([CreateBranchTip], CreateBranchButton, CreateBranchButton),
            ["stash"] = ([StashTip], StashButton, StashButton),
            ["pop"] = ([PopTip], PopButton, PopButton),
        };
        // Install and Relaunch in the click's frame: UpdateService hands the work to the quit path and Velopack's updater.
        UpdateButton.Click += (_, _) => (Application.Current as App)?.Updates?.ApplyAndRestart();
        Loaded += (_, _) =>
        {
            _root = XamlRoot;
            DialogGate.Changed -= OnDialogChanged;
            DialogGate.Changed += OnDialogChanged;
            // A QA build's fake update is Ready before any window, so no Changed comes for it: read it here too.
            if ((Application.Current as App)?.Updates is { } updates)
            {
                updates.Changed -= UpdateUpdateButton;
                updates.Changed += UpdateUpdateButton;
            }

            UpdateUpdateButton();
            UpdateActions();
        };
        Unloaded += (_, _) => StopDialogs();
    }

    /// <summary>The units of <paramref name="items"/> in their order: the leading ones first, each side in the order of
    /// its units' first stored item.</summary>
    internal static IEnumerable<CommandBarUnit> Ordered(IReadOnlyList<CommandBarItem> items)
    {
        int At(string id)
        {
            for (int index = 0; index < items.Count; index++)
            {
                if (string.Equals(items[index].Id, id, StringComparison.Ordinal))
                    return index;
            }

            return int.MaxValue;
        }

        return Units.OrderBy(unit => unit.Leading ? 0 : 1).ThenBy(unit => unit.Members.Min(member => At(member.Id)));
    }

    /// <summary>
    /// Lays the row out from the stored <paramref name="stored"/> value (<see cref="CommandBarItems.Parse"/>): each side's
    /// units in order, a unit with no shown item left out, a capsule's hidden members collapsed and its ends rounded on
    /// the shown ones. Only when the value changed. UI thread.
    /// </summary>
    private void ShowItems(string stored)
    {
        if (string.Equals(stored, _itemsShown, StringComparison.Ordinal))
            return;
        _itemsShown = stored;
        IReadOnlyList<CommandBarItem> items = CommandBarItems.Parse(stored);
        var shown = items.Where(item => item.Shown).Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        LeadingItems.Children.Clear();
        TrailingItems.Children.Clear();
        TrailingItems.Children.Add(UpdateTip);
        foreach (CommandBarUnit unit in Ordered(items))
        {
            var visible = unit.Members.Where(member => shown.Contains(member.Id)).ToList();
            if (visible.Count == 0)
                continue;
            if (unit.Members.Length > 1)
            {
                foreach ((string id, _) in unit.Members)
                {
                    foreach (FrameworkElement part in _members[id].Parts)
                        part.Visibility = shown.Contains(id) ? Visibility.Visible : Visibility.Collapsed;
                }

                for (int index = 0; index < visible.Count; index++)
                {
                    var (_, first, last) = _members[visible[index].Id];
                    RoundEnds(first, last, index == 0, index == visible.Count - 1);
                }
            }

            (unit.Leading ? LeadingItems : TrailingItems).Children.Add(_unitViews[unit.Members[0].Id]);
        }
    }

    /// <summary>A capsule member's corners: its outer left one round when it starts the capsule, its right one when it
    /// ends it, square inside.</summary>
    private static void RoundEnds(ButtonBase first, ButtonBase last, bool start, bool end)
    {
        double left = start ? 14 : 0;
        double right = end ? 14 : 0;
        if (ReferenceEquals(first, last))
        {
            first.CornerRadius = new CornerRadius(left, right, right, left);
            return;
        }

        first.CornerRadius = new CornerRadius(left, 0, 0, left);
        last.CornerRadius = new CornerRadius(0, right, right, 0);
    }

    /// <summary>Create Branch (RepoSession.createBranchAtHead at d4ecc67): the Create Branch form at HEAD's commit,
    /// labelled with the current branch or the short hash, then the branch (checked out when the form says so).</summary>
    private async Task CreateBranchAtHeadAsync()
    {
        if (_session is not { } session || session.ShownRefs?.Head.Commit is not { } head || XamlRoot is not { } root)
            return;
        string label = CurrentBranch(session) ?? head[..Math.Min(7, head.Length)];
        try
        {
            if (await OperationDialogs.CreateBranchAsync(root, label) is { } form)
                await session.CreateBranchAsync(form.Name, head, form.Checkout);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Create Branch (not run)", error);
        }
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
        // The tooltips show the live keys; the app's one store outlives the window.
        window.Manager.Shortcuts.Changed += UpdateActions;
        _branch.BranchPicked += OnBranchPicked;
        window.SelectedSessionChanged += Follow;
        // The library outlives the window: a closed window's bar is let go.
        window.Manager.ProfileLibrary.Changed += OnProfilesChanged;
        // The app-wide AI setup too ("Show AI features").
        AISetup.Shared.Changed += OnAISetupChanged;
        // The window's own terminals (they live as long as this bar).
        window.Terminals.StateChanged += OnTerminalStateChanged;
        // Customize Command Bar… in any window: read on the write worker, shown here on the UI thread.
        DispatcherQueue ui = DispatcherQueue;
        Action<PrefKey> follow = key =>
        {
            if (key != PrefKey.CommandBarItems)
                return;
            string items = window.Manager.Preferences.Get<string>(PrefKey.CommandBarItems);
            ui.TryEnqueue(() => ShowItems(items));
        };
        WindowManager.PreferenceChanged += follow;
        // The window's onboarding greys the whole bar while it runs (its card shows on every step until the tour's
        // spotlight, phase 7): its buttons and dropdowns run window actions the onboarding refuses
        // (Accelerators.Refused), several of them not through Accelerators. The card covers the bar too; this keeps an
        // automation click off it. The buttons' own states come back with it. While the tour's spotlight shows, the bar
        // stays enabled so the framed item looks normal: the layer takes every pointer event, the card is down and
        // Accelerators still refuses the keys and the palette.
        bool spotlightHooked = false;
        void UpdateOnboardingGate()
        {
            bool onboarding = Accelerators.IsOnboarding(window);
            if (onboarding && !spotlightHooked)
            {
                spotlightHooked = true;
                window.Spotlight.ShownChanged += UpdateOnboardingGate;
            }

            IsEnabled = !onboarding || (spotlightHooked && window.Spotlight.IsShown);
        }

        window.OnboardingChanged += UpdateOnboardingGate;
        // The static gate must not keep a closed window's bar (Unloaded may not come then).
        window.Closed += (_, _) =>
        {
            StopDialogs();
            WindowManager.PreferenceChanged -= follow;
            window.Manager.Shortcuts.Changed -= UpdateActions;
            window.Manager.ProfileLibrary.Changed -= OnProfilesChanged;
            AISetup.Shared.Changed -= OnAISetupChanged;
        };
        ShowItems(window.Manager.Preferences.Get<string>(PrefKey.CommandBarItems));
        Follow(window.SelectedSession);
        UpdateProfile();
    }

    /// <summary>The profiles were read or changed (an edit, a delete, a new default): the chip shows them. UI
    /// thread.</summary>
    private void OnProfilesChanged(object? sender, EventArgs e) => UpdateProfile();

    /// <summary>The AI setup changed ("Show AI features" among it): AI Chat shows or hides. UI thread.</summary>
    private void OnAISetupChanged(object? sender, EventArgs e) => UpdateAIChat(_session);

    /// <summary>AI Chat: hidden while "Show AI features" is off, greyed without a repo tab's session (a Welcome or
    /// missing repo tab; HeaderToolbar.swift 548-549 at ee39bcc).</summary>
    private void UpdateAIChat(RepoTabSession? session)
    {
        AIChatTip.Visibility = AISetup.Shared.ShowFeatures ? Visibility.Visible : Visibility.Collapsed;
        bool enabled = session is not null;
        AIChatButton.IsEnabled = enabled;
        _aiChatIcon.Opacity = enabled ? 1 : 0.45;
        SetTip(AIChatButton, AIChatTip, "AI Chat");
    }

    /// <summary>A tab's terminal drawer changed: Terminal follows when it is the selected tab's. UI thread.</summary>
    private void OnTerminalStateChanged(Guid tabId)
    {
        if (tabId == _window.Tabs.SelectedTabId)
            UpdateTerminal(_session);
    }

    /// <summary>Terminal: checked while the selected tab's drawer shows, greyed without a repo tab's session (a
    /// Welcome or missing repo tab); its tooltip says Hide only for a started shell (a pending drawer's click starts
    /// it, as View › Show Terminal).</summary>
    private void UpdateTerminal(RepoTabSession? session)
    {
        TerminalDrawerState state = session is not null && _window.Tabs.SelectedTabId is { } tab
            ? _window.Terminals.StateOf(tab)
            : default;
        TerminalButton.IsEnabled = session is not null;
        TerminalButton.IsChecked = state.Shown;
        SetTip(TerminalButton, TerminalTip, _window.Manager.Shortcuts.Help(
            state.Shown && !state.IsPending ? "Hide Terminal" : "Show Terminal", ShortcutCommand.ToggleTerminal));
    }

    /// <summary>
    /// The profile chip from the selected tab (<see cref="ProfilePicker.ChipOf"/>): its profile's dot and name, a
    /// hollow ring and "No Profile" for none, the orange warning and the name for a missing workspace profile; hidden
    /// without a repo tab. Written only when it changed. UI thread.
    /// </summary>
    private void UpdateProfile()
    {
        WindowTabs tabs = _window.Tabs;
        ProfileChip? chip = tabs.SelectedIndex is { } index ? ProfilePicker.ChipOf(tabs.Tabs[index], _window) : null;
        if (_profileUpdated && chip == _profileShown)
            return;
        _profileUpdated = true;
        _profileShown = chip;
        if (chip is not { } shown)
        {
            ProfileButton.Visibility = Visibility.Collapsed;
            return;
        }

        ProfileTitle.Text = shown.Title;
        ToolTipService.SetToolTip(ProfileButton, shown.ToolTip);
        AutomationProperties.SetHelpText(ProfileButton, shown.ToolTip);
        AutomationProperties.SetName(ProfileButton,
            shown.IsMissing ? $"Profile {shown.Title}, missing" : $"Profile {shown.Title}");
        ProfileWarning.Visibility = shown.IsMissing ? Visibility.Visible : Visibility.Collapsed;
        ProfileDot.Visibility = shown.IsMissing ? Visibility.Collapsed : Visibility.Visible;
        if (shown.Hex is { } hex)
        {
            ProfileDot.Fill = TabColors.Brush(TabStrip.ProfileColor(hex));
            ProfileDot.Stroke = null;
        }
        else
        {
            ProfileDot.Fill = null;
            ProfileDot.Stroke = TabColors.Brush(Colors.White, 0.6);
        }

        ProfileButton.Visibility = Visibility.Visible;
    }

    /// <summary>The profile picker, built as it opens, for the selected tab (<see cref="ProfilePicker.Entries"/>); a
    /// pick runs at once.</summary>
    private void FillProfileMenu()
    {
        ProfileMenu.Items.Clear();
        if (_window.Tabs.SelectedTabId is not { } id)
            return;
        foreach (MenuFlyoutItemBase entry in ProfilePicker.Entries(_window, id, action => action()))
            ProfileMenu.Items.Add(entry);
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
            old.RemoteTagsChanged -= UpdateActions;
            old.Loaded -= OnSessionLoaded;
        }

        _session = session;
        if (session is not null)
        {
            session.HistoryChanged += UpdateActions;
            session.WritesChanged += UpdateActions;
            // The remote names Push's target falls back to (DefaultRemote) come with it.
            session.RemoteTagsChanged += UpdateActions;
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
        if ((Application.Current as App)?.Updates is { } updates)
            updates.Changed -= UpdateUpdateButton;
        _root = null;
    }

    /// <summary>The Update button shows while an update is Ready, its tooltip naming the version (already sanitized by
    /// <see cref="UpdateService"/>). Raised on the UI thread by <see cref="UpdateService.Changed"/>.</summary>
    private void UpdateUpdateButton()
    {
        UpdateService? updates = (Application.Current as App)?.Updates;
        bool shown = updates is { UpdateAvailable: true };
        UpdateTip.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        if (shown)
            SetTip(UpdateButton, UpdateTip, $"Install Histq {updates!.PendingVersion}");
    }

    /// <summary>
    /// The branch dropdown (<see cref="BranchPicker.Update"/>), then Undo, Redo, Sync (<see cref="UpdateSync"/>), Stash and
    /// Pop from the followed session: History from <see cref="RepoTabSession.Availability"/> (off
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

        UpdateSync(session);
        UpdateAIChat(session);
        UpdateTerminal(session);

        // Create Branch while HEAD is at a commit (ToolbarAction.isEnabled at d4ecc67), its live key in the tooltip.
        bool canBranch = session?.ShownRefs?.Head.Commit is not null;
        CreateBranchButton.IsEnabled = canBranch;
        CreateBranchIcon.Opacity = canBranch ? 1 : 0.4;
        SetTip(CreateBranchButton, CreateBranchTip,
            _window.Manager.Shortcuts.Help("Create a branch at HEAD", ShortcutCommand.CreateBranch));

        // Until a stash write's data is handed out, the status and the newest stash may be older than it.
        bool stale = session?.StashesStale == true;
        bool stashing = stale || session?.IsBusy(new WriteKey(WriteAction.Stash)) == true;
        StashButton.IsEnabled = !stashing && session?.ShownStatus is { Entries.Count: > 0 };
        ShortcutStore shortcuts = _window.Manager.Shortcuts;
        SetTip(StashButton, StashTip,
            session is null ? "Stash" : stashing ? "Stash: running…"
            : shortcuts.Help("Stash every change", ShortcutCommand.Stash));

        bool popping = stale || session?.IsBusy(new WriteKey(WriteAction.Pop)) == true;
        Stash? newest = session?.NewestStash;
        PopButton.IsEnabled = !popping && newest is not null;
        SetTip(PopButton, PopTip,
            session is null ? "Pop"
            : popping ? "Pop: running…"
            : newest is null ? "No stash to pop"
            : shortcuts.Help($"Pop {newest.Selector}: {DisplayText.Sanitize(newest.Message)}", ShortcutCommand.PopStash));

        SetTip(PaletteButton, PaletteTip, shortcuts.Help("Command Palette", ShortcutCommand.CommandPalette));
        SetTip(SettingsButton, SettingsTip, shortcuts.Help("Settings", ShortcutCommand.Settings));
    }

    /// <summary>
    /// Pull ▾, Push ▾ and Fetch from <paramref name="session"/> (ToolbarAction isEnabled and help, HeaderToolbar.swift
    /// 530-534 and 1440-1458 at 888c259): Pull with a current branch, Push with a current branch that has a push target
    /// ("Add a remote to push" without one), Fetch once the tab has its first rows (git is resolved then); each off while
    /// its own operation runs (<see cref="WriteAction.Pull"/>, <see cref="WriteAction.Push"/>, <see cref="WriteAction.Fetch"/>),
    /// its tooltip then "Pull: running…". An arrow is enabled with its button (HeaderToolbar.swift 714). Without a
    /// session all are off.
    /// </summary>
    private void UpdateSync(RepoTabSession? session)
    {
        string? branch = session is null ? null : CurrentBranch(session);

        bool pulling = session?.IsBusy(new WriteKey(WriteAction.Pull)) == true;
        PullButton.IsEnabled = PullOptionsButton.IsEnabled = !pulling && branch is not null;
        ShortcutStore shortcuts = _window.Manager.Shortcuts;
        SetTip(PullButton, PullTip,
            pulling ? "Pull: running…" : shortcuts.Help("Pull the current branch", ShortcutCommand.Pull));

        bool pushing = session?.IsBusy(new WriteKey(WriteAction.Push)) == true;
        bool target = branch is not null && session!.PushTargetOf(branch) is not null;
        PushButton.IsEnabled = PushOptionsButton.IsEnabled = !pushing && target;
        SetTip(PushButton, PushTip,
            pushing ? "Push: running…" : branch is not null && !target ? "Add a remote to push"
            : shortcuts.Help("Push the current branch", ShortcutCommand.Push));

        bool fetching = session?.IsBusy(new WriteKey(WriteAction.Fetch)) == true;
        FetchButton.IsEnabled = !fetching && session?.HasRows == true;
        SetTip(FetchButton, FetchTip,
            fetching ? "Fetch: running…" : shortcuts.Help("Fetch all remotes", ShortcutCommand.FetchAll));
    }

    /// <summary>
    /// A Repository command's key or menu item (Fetch All, Pull, Push, Stash, Pop Stash; HistqApp.swift
    /// performRepoAction at d4ecc67): runs as a click on its button would, only while that button is enabled (its
    /// state follows the session's writes, data and dialogs in the same frame). UI thread.
    /// </summary>
    internal void RunRepoCommand(ShortcutCommand command)
    {
        if (RepoCommandButton(command) is { IsEnabled: true } button)
        {
            if (button == FetchButton)
                Fetch();
            else if (button == PullButton)
                Pull();
            else if (button == PushButton)
                Push();
            else if (button == StashButton)
                Stash();
            else
                Pop();
        }
    }

    /// <summary>Create Branch (Ctrl+B, <see cref="Accelerators"/>): the button's action, while the button is
    /// enabled.</summary>
    internal void CreateBranch()
    {
        if (CreateBranchButton.IsEnabled)
            _ = CreateBranchAtHeadAsync();
    }

    /// <summary>Whether <see cref="RunRepoCommand"/> runs <paramref name="command"/> now (the Repository menu's items
    /// as it opens).</summary>
    internal bool CanRunRepoCommand(ShortcutCommand command) => RepoCommandButton(command) is { IsEnabled: true };

    private ButtonBase? RepoCommandButton(ShortcutCommand command) => command switch
    {
        ShortcutCommand.FetchAll => FetchButton,
        ShortcutCommand.Pull => PullButton,
        ShortcutCommand.Push => PushButton,
        ShortcutCommand.Stash => StashButton,
        ShortcutCommand.PopStash => PopButton,
        _ => null,
    };

    private void Fetch() => _ = _session?.FetchAllAsync();

    // The preferred mode (null: the session reads PrefKey.PullMode), as ToolbarAction.perform at 888c259.
    private void Pull() => _ = _session?.PullAsync();

    private void Push()
    {
        if (_session is { } session && CurrentBranch(session) is { } branch)
            _ = session.PushAsync(branch);
    }

    private void Stash() => _ = _session?.StashAllAsync();

    private void Pop() => _ = _session?.PopNewestStashAsync();

    /// <summary>The checked-out branch of <paramref name="session"/>'s refs as handed out (RepoSession.currentBranch at
    /// 888c259: an unborn branch too), raw; null when detached or before the refs are read. UI thread.</summary>
    private static string? CurrentBranch(RepoTabSession session) => session.ShownRefs?.Head switch
    {
        Head.Branch branch => branch.Name,
        Head.Unborn unborn => unborn.Name,
        _ => null,
    };

    /// <summary>
    /// Pull ▾, built as it opens (GraphMenus.pull at 888c259): Fetch All, then Pull (fast-forward if possible), Pull
    /// (fast-forward only) and Pull (rebase), the pulls enabled with a current branch and off while a pull runs, Fetch All
    /// off while a fetch runs.
    /// </summary>
    private void FillPullMenu()
    {
        PullMenu.Items.Clear();
        if (_session is not { } session)
            return;
        MenuFlyoutItem fetch = Plain("Fetch All", () => _ = session.FetchAllAsync());
        fetch.IsEnabled = session.HasRows && !session.IsBusy(new WriteKey(WriteAction.Fetch));
        PullMenu.Items.Add(fetch);
        PullMenu.Items.Add(new MenuFlyoutSeparator());
        bool enabled = CurrentBranch(session) is not null && !session.IsBusy(new WriteKey(WriteAction.Pull));
        foreach (var (text, mode) in new[]
        {
            ("Pull (fast-forward if possible)", GitOperations.PullMode.FastForward),
            ("Pull (fast-forward only)", GitOperations.PullMode.FastForwardOnly),
            ("Pull (rebase)", GitOperations.PullMode.Rebase),
        })
        {
            MenuFlyoutItem item = Plain(text, () => _ = session.PullAsync(mode));
            item.IsEnabled = enabled;
            PullMenu.Items.Add(item);
        }
    }

    /// <summary>
    /// Push ▾, built as it opens (GraphMenus.push at 888c259): Push, then Force Push (with lease)… (confirmed by the
    /// session first), enabled when the push target has a lease; empty without a current branch or a push target. Off
    /// while a push runs.
    /// </summary>
    private void FillPushMenu()
    {
        PushMenu.Items.Clear();
        if (_session is not { } session || CurrentBranch(session) is not { } branch
            || session.PushTargetOf(branch) is not { } target)
            return;
        bool idle = !session.IsBusy(new WriteKey(WriteAction.Push));
        MenuFlyoutItem push = Plain("Push", () => _ = session.PushAsync(branch));
        push.IsEnabled = idle;
        PushMenu.Items.Add(push);
        MenuFlyoutItem force = Plain("Force Push (with lease)…", () => _ = session.PushAsync(branch, force: true));
        force.IsEnabled = idle && target.Lease is not null;
        PushMenu.Items.Add(force);
    }

    /// <summary>The tooltip on the button's hit-testable wrapper (a greyed button shows none) and the button's help
    /// text in UI Automation, written only when it changed.</summary>
    internal static void SetTip(ButtonBase button, Border tip, string text)
    {
        if (ToolTipService.GetToolTip(tip) is string shown && string.Equals(shown, text, StringComparison.Ordinal))
            return;
        ToolTipService.SetToolTip(tip, text);
        AutomationProperties.SetHelpText(button, text);
    }

    /// <summary>The item the onboarding tour's <paramref name="target"/> frames (HeaderToolbar.frame(of:) at dc864cb), a
    /// whole capsule for History, Sync and Branch Actions; null for a target that is not the command bar's. A hidden
    /// unit is left out of the row, so <see cref="SpotlightTargets"/> finds it detached.</summary>
    internal FrameworkElement? SpotlightItem(SpotlightTarget target) => target switch
    {
        SpotlightTarget.WorkspaceMenu => WorkspaceLabel,
        SpotlightTarget.RepoMenu => RepoButton,
        SpotlightTarget.BranchMenu => BranchTip,
        SpotlightTarget.Profile => ProfileButton,
        SpotlightTarget.History => HistoryGroup,
        SpotlightTarget.Sync => SyncGroup,
        SpotlightTarget.BranchActions => BranchGroup,
        SpotlightTarget.Terminal => TerminalTip,
        SpotlightTarget.Search => PaletteTip,
        _ => null,
    };

    /// <summary>Brings the repo dropdown in line with the selected tab: its folder's name (never the tab's alias, which
    /// only shortens the tab itself) and its path as tooltip.</summary>
    internal void Update()
    {
        // Before the early return: a pick or a library change on the same tab repaints the chip.
        UpdateProfile();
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
        // A workspace's tabs name profiles by its file: a missing one shows as such.
        if (_window is not null)
            UpdateProfile();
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
    /// once, as a click on it does), the recent repos not open here (a pick opens it), then Open…, Clone… (the Mac's
    /// File › Clone…, HistqApp.swift 1766 at 888c259: the Clone dialog, <see cref="WindowManager.CloneAsync"/>, on a
    /// Welcome tab too), Settings… and, on a repo tab, Show Reflog, Optimize Repository… (<see cref="OptimizeRepository"/>;
    /// off while one runs), Apply Patch… and Apply Patch from Clipboard (the
    /// Apply Patch dialog, <see cref="ApplyPatchDialog"/>; off with the reason during an operation) and the
    /// Submodules submenu (the Mac's RepoMenus.repository, GraphMenus.swift 1140-1166 at 888c259: Add Submodule…,
    /// Update All, Sync All, as the Submodules card's menu, <see cref="SidebarView.SubmodulesMenu"/>, so a repo with no
    /// submodules, which has no card, can add one), each disabled until its first rows (git is resolved then). Fetch All is the Sync capsule's
    /// (the Mac's repository menu has none). Listing compares paths as strings only, so a UNC entry is never probed
    /// until it is picked.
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
        ShortcutStore shortcuts = _window.Manager.Shortcuts;
        var openItem = new MenuFlyoutItem
        {
            Text = "Open…",
            KeyboardAcceleratorTextOverride = shortcuts.Display(ShortcutCommand.Open) ?? "",
        };
        openItem.Click += (_, _) => _window.Manager.ChooseFolder(_window);
        RepoMenu.Items.Add(openItem);
        MainWindow window = _window;
        MenuFlyoutItem clone = _repoActions.Item("Clone…", () => _ = window.Manager.CloneAsync(window));
        clone.KeyboardAcceleratorTextOverride = shortcuts.Display(ShortcutCommand.Clone) ?? "";
        RepoMenu.Items.Add(clone);
        // On every tab, a Welcome one too (the repository's actions below are for a repo tab only).
        var settings = new MenuFlyoutItem
        {
            Text = "Settings…",
            KeyboardAcceleratorTextOverride = shortcuts.Display(ShortcutCommand.Settings) ?? "",
        };
        settings.Click += (_, _) => _window.Manager.OpenSettings();
        RepoMenu.Items.Add(settings);

        // The repository's own actions (RepoMenus.repository at 52c12c9), for a repo tab: disabled until its first rows.
        if (_window.SelectedSession is not { } session)
            return;
        AddSeparator();
        MenuFlyoutItem reflog = Plain("Show Reflog", () => session.SelectTool(new RepoTool.Reflog()));
        reflog.IsEnabled = session.HasRows;
        RepoMenu.Items.Add(reflog);
        // Optimize Repository… (RepoMenus.repository, GraphMenus.swift 1155-1172 at d4ecc67): confirmed, off while one
        // runs; run once the menu closed (its confirm opens).
        RepoMenu.Items.Add(_repoActions.Item("Optimize Repository…", () => OptimizeRepository(session),
            enabled: session.HasRows && !session.IsOptimizing));
        // Apply Patch… and Apply Patch from Clipboard (RepoMenus.repository at 888c259): the preview dialog, off with the
        // reason during an operation; run once the menu closed (a picker or a dialog opens).
        AddSeparator();
        string? applyReason = session.ApplyPatchMenuReason;
        bool canApply = session.HasRows && applyReason is null;
        MenuFlyoutItem applyPatch = _repoActions.Item("Apply Patch…",
            () => _ = ApplyPatchDialog.FromFileAsync(window, session), enabled: canApply, toolTip: applyReason);
        applyPatch.KeyboardAcceleratorTextOverride = shortcuts.Display(ShortcutCommand.ApplyPatch) ?? "";
        RepoMenu.Items.Add(applyPatch);
        MenuFlyoutItem applyClipboard = _repoActions.Item("Apply Patch from Clipboard",
            () => _ = ApplyPatchDialog.FromClipboardAsync(window, session), enabled: canApply, toolTip: applyReason);
        applyClipboard.KeyboardAcceleratorTextOverride = shortcuts.Display(ShortcutCommand.ApplyClipboardPatch) ?? "";
        RepoMenu.Items.Add(applyClipboard);
        if (_window.SelectedMenuHost is not { } host || !ReferenceEquals(host.Session, session))
            return;
        AddSeparator();
        var submodules = new MenuFlyoutSubItem { Text = "Submodules", IsEnabled = session.HasRows };
        foreach (MenuFlyoutItemBase item in SidebarView.SubmodulesMenu(host, _repoActions))
            submodules.Items.Add(item);
        RepoMenu.Items.Add(submodules);
    }

    /// <summary>
    /// Optimize Repository… of the Repository menu and the palette (RepoMenus.repository, GraphMenus.swift 1155-1172 at
    /// d4ecc67): asks first, not as a destructive action (it touches no branch, file or change), then runs
    /// <see cref="RepoTabSession.OptimizeRepositoryAsync"/>, whose running status, toast and refusal of a second run are
    /// the session's. Nothing while another dialog is up in the window or once the session closed. UI thread.
    /// </summary>
    internal void OptimizeRepository(RepoTabSession session) => _ = OptimizeRepositoryAsync(session);

    private async Task OptimizeRepositoryAsync(RepoTabSession session)
    {
        try
        {
            if (session.IsOptimizing || _window.Content?.XamlRoot is not { } root)
                return;
            (ConfirmChoice? choice, _) = await ConfirmDialog.ChooseAsync(root,
                new DialogText("Optimize the repository?"),
                new DialogText("Writes a commit-graph file so history and the graph load faster in big repositories. It "
                    + "is safe: no branch, file or change is touched. It can take a while on a large repository."),
                "Optimize", null, "Cancel", isDestructive: false, asksAlways: false);
            if (choice == ConfirmChoice.Primary)
                await session.OptimizeRepositoryAsync();
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Optimize Repository (not run)", error);
        }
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

/// <summary>A capsule of the command bar's buttons (Sync): a Group in UI Automation, named by its
/// <see cref="AutomationProperties.NameProperty"/>, so vmpal_tree finds its buttons under it.</summary>
public sealed partial class CommandCapsule : StackPanel
{
    protected override AutomationPeer OnCreateAutomationPeer() => new CommandCapsuleAutomationPeer(this);

    private sealed partial class CommandCapsuleAutomationPeer(CommandCapsule owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Group;

        protected override string GetClassNameCore() => nameof(CommandCapsule);

        protected override bool IsControlElementCore() => true;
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

/// <summary>A command bar unit: its title in Customize Command Bar…, whether it sits on the leading side, and its items
/// (<see cref="CommandBarItems"/> ids and their labels), which move together.</summary>
internal sealed record CommandBarUnit(string Title, bool Leading, params (string Id, string Label)[] Members);
