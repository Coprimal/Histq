// Settings › General, its fetch rows (task 8.1), ported from App/Settings/GeneralSettings.swift at 24127bc: "Fetch
// automatically" (the interval, offeredAutoFetchMinutes) and "Prune on fetch" in the "Pull and fetch" group; and the
// "Notifications" group's "Operation toasts" (All / Errors only, GeneralSettings.swift 17 and 83 at 888c259); the "Merge
// tool" group's "External merge tool" (GeneralSettings.swift 93-104 at d4011a0, task 4.4 of M7); and the "Avatars"
// group's "Commit avatars" (AppearanceSettings.swift at 76522de, task 18.4 of M8; it moves to Appearance in M11). Each
// change is saved at once (WindowManager.SetPreference), every open tab follows the interval and every window's toasts
// the level; the conflict editor reads the merge tool when it runs it; every graph draws its avatars again in the mode
// picked (WindowManager.SetAvatarMode). The other General rows (default profile, pull, auto-stash, submodules, git,
// onboarding) come with M6 and M11.
// Windows: its rows are tagged with the AI chat's catalog ids for SettingsWindow.Reveal (M9 task 12.3), and the rows a
// chat's Apply can change (interval, prune, toasts, avatars) follow their preference while the window is open.
using System.Diagnostics;
using Histq.App.AI.Chat;
using Histq.App.Repo;
using Histq.App.Shell;
using Histq.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Histq.App.Settings;

internal static partial class SettingsPanes
{
    static partial void CreateGeneral(SettingsWindow window, ref UIElement? pane) => pane = new GeneralFetchPane(window);
}

/// <summary>
/// Settings › General's fetch, notification, merge tool and avatar rows. The four preferences are read off the UI
/// thread (a read may wait for a preference write): skeleton cards show until they are, then the groups with their
/// controls set, and only then are the controls followed, so showing a value never writes it back. A stored interval that is not offered (a
/// hand-written one, which auto-fetch reads as off) selects nothing, as on the Mac, and is left as it is. The toast
/// level stores the Mac's "all" / "errors"; any other stored value shows as All (ToastLevel.current). The avatar mode is
/// the graphs' (WindowManager.GraphLook, read at launch), shown at once; an unknown stored value shows as Generated
/// (AvatarModes.Parse) and is left as it is until another mode is picked. A value written elsewhere (the AI chat's
/// Apply) shows while the window is open: read on the preference write worker, then set on the UI thread without being
/// written back. UI thread.
/// </summary>
internal sealed class GeneralFetchPane : StackPanel, ISettingsRevealPane
{
    /// <summary>The intervals offered, in minutes, Off (0) first (GeneralSettings.offeredAutoFetchMinutes).</summary>
    internal static readonly IReadOnlyList<int> Intervals = [0, .. RepoTabSession.OfferedAutoFetchMinutes];

    /// <summary>The toast levels offered, as stored (ToastLevel.allCases), and their titles.</summary>
    internal static readonly IReadOnlyList<(string Value, string Title)> ToastLevels =
        [("all", "All"), ("errors", "Errors only")];

    private readonly WindowManager _manager;
    private readonly Border _skeleton = SettingsRows.SkeletonCard(2);
    private readonly Border _notificationsSkeleton = SettingsRows.SkeletonCard(1);
    private readonly StackPanel _group;
    private readonly StackPanel _notifications;
    private readonly ComboBox _interval = new() { MinWidth = 120 };
    private readonly ToggleSwitch _prune = SettingsRows.Switch("Prune on fetch");
    private readonly ComboBox _toastLevel = new() { MinWidth = 120 };
    private readonly Border _mergeToolSkeleton = SettingsRows.SkeletonCard(1);
    private readonly StackPanel _mergeToolGroup;
    private readonly TextBox _mergeTool = new() { PlaceholderText = "git's merge.tool", MinWidth = 180, MaxWidth = 220 };
    private readonly ComboBox _avatarMode = new() { MinWidth = 120 };
    private readonly FontIcon _avatarNoteIcon = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Top };
    private readonly DispatcherQueue _ui = DispatcherQueue.GetForCurrentThread();
    private readonly Dictionary<string, FrameworkElement> _revealRows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FrameworkElement> _revealGroups = new(StringComparer.Ordinal);

    /// <summary>A control is being set from its preference: its change handler writes nothing.</summary>
    private bool _showing;
    private bool _loaded;
    private bool _closed;

    internal GeneralFetchPane(SettingsWindow window)
    {
        _manager = window.Manager;
        Spacing = SettingsWindow.CardSpacing;
        AutomationProperties.SetName(_interval, "Fetch automatically");
        foreach (int minutes in Intervals)
            _interval.Items.Add(minutes == 0 ? "Off" : $"{minutes} min");

        _group = SettingsRows.Group("Pull and fetch", null, out StackPanel rows);
        rows.Children.Add(Tagged("fetch_automatically", SettingsRows.Row("Fetch automatically",
            "Fetches all remotes of each open tab at this interval, every 3 minutes by default. The repo's own hooks and "
            + "credential helpers never run in an automatic fetch.", _interval)));
        rows.Children.Add(SettingsRows.Divider());
        rows.Children.Add(Tagged("prune_on_fetch", SettingsRows.Row("Prune on fetch",
            "Removes remote branches that no longer exist on their remote.", _prune)));
        _group.Visibility = Visibility.Collapsed;

        AutomationProperties.SetName(_toastLevel, "Operation toasts");
        foreach ((string _, string title) in ToastLevels)
            _toastLevel.Items.Add(title);
        _notifications = SettingsRows.Group("Notifications", null, out StackPanel notificationRows);
        notificationRows.Children.Add(Tagged("operation_toasts", SettingsRows.Row("Operation toasts",
            "A short card at the bottom right after a push, pull, fetch, commit or other operation, where an error shows "
            + "with its details. Errors only hides the successes.", _toastLevel)));
        _notifications.Visibility = Visibility.Collapsed;

        AutomationProperties.SetName(_mergeTool, "External merge tool");
        _mergeToolGroup = SettingsRows.Group("Merge tool", null, out StackPanel mergeToolRows);
        mergeToolRows.Children.Add(Tagged("external_merge_tool", SettingsRows.Row("External merge tool",
            "A git mergetool name (vscode, kdiff3, meld…) for \"Open in external merge tool\". Empty: the tool your git "
            + "config names.", _mergeTool)));
        _mergeToolGroup.Visibility = Visibility.Collapsed;

        AutomationProperties.SetName(_avatarMode, "Commit avatars");
        foreach (AvatarMode mode in AvatarModes.Offered)
            _avatarMode.Items.Add(AvatarTitle(mode));
        StackPanel avatars = SettingsRows.Group("Avatars", null, out StackPanel avatarRows);
        avatarRows.Children.Add(Tagged("commit_avatars", SettingsRows.Row("Commit avatars",
            "Generated: a pattern from each author's email, drawn on this computer. Colored: the initials on a soft color "
            + "of each author's own.", _avatarMode)));
        avatarRows.Children.Add(SettingsRows.Divider());
        avatarRows.Children.Add(AvatarNote());
        // The graphs' mode, already in memory: shown at once, then followed.
        string stored = _manager.GraphLook.AvatarMode;
        _avatarMode.SelectedIndex = IndexOf(AvatarModes.Parse(stored));
        ShowAvatarNote(AvatarModes.Parse(stored));
        _avatarMode.SelectionChanged += OnAvatarModeChanged;

        _revealGroups["Pull and fetch"] = _group;
        _revealGroups["Notifications"] = _notifications;
        _revealGroups["Merge tool"] = _mergeToolGroup;
        _revealGroups["Avatars"] = avatars;
        AssertTagged();

        // Values written elsewhere (the AI chat's Apply), followed until the window closes.
        Preferences preferences = _manager.Preferences;
        Action<PrefKey> follow = key => OnPreferenceChanged(preferences, key);
        WindowManager.PreferenceChanged += follow;
        _manager.GraphLookChanged += OnGraphLookChanged;
        window.Closed += (_, _) =>
        {
            _closed = true;
            WindowManager.PreferenceChanged -= follow;
            _manager.GraphLookChanged -= OnGraphLookChanged;
        };

        Children.Add(_skeleton);
        Children.Add(_group);
        Children.Add(_notificationsSkeleton);
        Children.Add(_notifications);
        Children.Add(_mergeToolSkeleton);
        Children.Add(_mergeToolGroup);
        Children.Add(avatars);
        _ = LoadAsync();
    }

    /// <summary>Reads the four preferences off the UI thread, shows them, then follows the controls. Never
    /// throws.</summary>
    private async Task LoadAsync()
    {
        Preferences preferences = _manager.Preferences;
        int minutes;
        bool prune;
        string? level;
        string? tool;
        try
        {
            (minutes, prune, level, tool) = await Task.Run(() =>
                (preferences.Get<int>(PrefKey.AutoFetchMinutes), preferences.Get<bool>(PrefKey.PruneOnFetch),
                    preferences.Get<string>(PrefKey.ToastLevel), preferences.Get<string>(PrefKey.MergeTool)));
        }
        catch (Exception error)
        {
            CrashLog.Recovered("GeneralFetchPane (defaults shown)", error);
            (minutes, prune, level, tool) = ((int)PrefKey.AutoFetchMinutes.Default, (bool)PrefKey.PruneOnFetch.Default,
                (string)PrefKey.ToastLevel.Default, (string)PrefKey.MergeTool.Default);
        }

        _interval.SelectedIndex = IntervalIndex(minutes);
        _prune.IsOn = prune;
        _interval.SelectionChanged += OnIntervalChanged;
        _prune.Toggled += (_, _) =>
        {
            if (!_showing)
                _ = _manager.SetPreference(PrefKey.PruneOnFetch, _prune.IsOn);
        };
        _skeleton.Visibility = Visibility.Collapsed;
        _group.Visibility = Visibility.Visible;

        _toastLevel.SelectedIndex = string.Equals(level, ToastLevels[1].Value, StringComparison.Ordinal) ? 1 : 0;
        _toastLevel.SelectionChanged += OnToastLevelChanged;
        _notificationsSkeleton.Visibility = Visibility.Collapsed;
        _notifications.Visibility = Visibility.Visible;

        // Saved as typed (a name the conflict editor finds not to be a tool name is refused when it runs it).
        _mergeTool.Text = tool ?? "";
        _mergeTool.TextChanged += (_, _) => _ = _manager.SetPreference(PrefKey.MergeTool, _mergeTool.Text);
        _mergeToolSkeleton.Visibility = Visibility.Collapsed;
        _mergeToolGroup.Visibility = Visibility.Visible;
        _loaded = true;
        ContentShown?.Invoke(this, EventArgs.Empty);
    }

    // MARK: Reveal

    public bool IsContentShown => _loaded;

    public event EventHandler? ContentShown;

    public FrameworkElement? RevealRow(string rowId) => _revealRows.GetValueOrDefault(rowId);

    public FrameworkElement? RevealGroup(string title) => _revealGroups.GetValueOrDefault(title);

    /// <summary><paramref name="row"/>, tagged with the catalog id <paramref name="id"/>.</summary>
    private Grid Tagged(string id, Grid row)
    {
        _revealRows[id] = row;
        return row;
    }

    /// <summary>Every General row of the AI chat's catalog has its tag here.</summary>
    [Conditional("DEBUG")]
    private void AssertTagged()
    {
        foreach (string id in AISettingsCatalog.Ids)
        {
            if (AISettingsCatalog.LocationOf(id) is { PaneId: "general", RowId: { } rowId })
                Debug.Assert(_revealRows.ContainsKey(rowId), $"GeneralFetchPane: no row tagged {rowId}");
        }
    }

    // MARK: Values written elsewhere

    /// <summary>A preference was written (the write worker): a row's new value is read here, then shown on the UI
    /// thread. The merge tool's field is not followed (no Apply writes it; typing would race its own writes).</summary>
    private void OnPreferenceChanged(Preferences preferences, PrefKey key)
    {
        if (_closed)
            return;
        try
        {
            Follow(preferences, key);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("GeneralFetchPane (a changed preference not shown)", error);
        }
    }

    /// <summary>Reads the row's new value (the write worker) and shows it on the UI thread.</summary>
    private void Follow(Preferences preferences, PrefKey key)
    {
        switch (key)
        {
            case PrefKey.AutoFetchMinutes:
                int minutes = preferences.Get<int>(key);
                _ui.TryEnqueue(() => Show(() => _interval.SelectedIndex = IntervalIndex(minutes)));
                break;
            case PrefKey.PruneOnFetch:
                bool prune = preferences.Get<bool>(key);
                _ui.TryEnqueue(() => Show(() => _prune.IsOn = prune));
                break;
            case PrefKey.ToastLevel:
                bool errors = string.Equals(preferences.Get<string>(key), ToastLevels[1].Value, StringComparison.Ordinal);
                _ui.TryEnqueue(() => Show(() => _toastLevel.SelectedIndex = errors ? 1 : 0));
                break;
        }
    }

    /// <summary>The graphs' avatar mode changed (here, or by the AI chat's Apply): the picker and its note follow.</summary>
    private void OnGraphLookChanged(object? sender, EventArgs e)
    {
        AvatarMode mode = AvatarModes.Parse(_manager.GraphLook.AvatarMode);
        Show(() =>
        {
            _avatarMode.SelectedIndex = IndexOf(mode);
            ShowAvatarNote(mode);
        });
    }

    /// <summary>Sets a control from its preference without its handler writing it back. UI thread.</summary>
    private void Show(Action set)
    {
        if (_closed)
            return;
        _showing = true;
        try
        {
            set();
        }
        finally
        {
            _showing = false;
        }
    }

    /// <summary>The offered interval's index; -1 (nothing selected) for one not offered.</summary>
    private static int IntervalIndex(int minutes)
    {
        for (int at = 0; at < Intervals.Count; at++)
        {
            if (Intervals[at] == minutes)
                return at;
        }

        return -1;
    }

    /// <summary>The Mac's mode titles (AppearanceSettings.avatarTitle).</summary>
    internal static string AvatarTitle(AvatarMode mode) => mode switch
    {
        AvatarMode.Real => "Real",
        AvatarMode.Initials => "Initials",
        AvatarMode.Colored => "Colored",
        _ => "Generated",
    };

    private static int IndexOf(AvatarMode mode)
    {
        for (int at = 0; at < AvatarModes.Offered.Count; at++)
        {
            if (AvatarModes.Offered[at] == mode)
                return at;
        }

        return 0;
    }

    /// <summary>What real avatars send, and where avatars come from (the Mac's note, without its remote owners' logos,
    /// which Windows does not load): an info icon, a warning one while Real is picked.</summary>
    private StackPanel AvatarNote()
    {
        var note = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        _avatarNoteIcon.Foreground = SettingsRows.Secondary;
        note.Children.Add(_avatarNoteIcon);
        TextBlock text = SettingsRows.Caption(
            "Real avatars send each author's email hash to gravatar.com and GitHub logins to GitHub to download their "
            + "pictures. GitHub's bots always show theirs. On the PRs tab and the pull request and issue pages, GitHub, "
            + "GitLab and Bitbucket Cloud accounts always show their avatars. Avatars come over https only, from "
            + "gravatar.com and these hosts: GitHub (github.com, GitHub Enterprise Server), GitLab (gitlab.com, your "
            + "GitLab Self-Managed host), Bitbucket (bitbucket.org, your Bitbucket Data Center host) and Azure DevOps "
            + "(dev.azure.com).");
        text.MaxWidth = 560;
        note.Children.Add(text);
        return note;
    }

    /// <summary>The note's icon: a warning while Real is picked, else an info mark (Segoe Fluent Icons).</summary>
    private void ShowAvatarNote(AvatarMode mode) =>
        _avatarNoteIcon.Glyph = mode == AvatarMode.Real ? "\uE7BA" : "\uE946";

    /// <summary>A mode picked: saved, and every graph draws its avatars again in it.</summary>
    private void OnAvatarModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_showing || _avatarMode.SelectedIndex is not (int index and >= 0) || index >= AvatarModes.Offered.Count)
            return;
        AvatarMode mode = AvatarModes.Offered[index];
        ShowAvatarNote(mode);
        _manager.SetAvatarMode(AvatarModes.Name(mode));
    }

    /// <summary>A level picked: saved, and every window's toasts follow it (ToastHost.FollowLevel).</summary>
    private void OnToastLevelChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_showing && _toastLevel.SelectedIndex is int index && index >= 0 && index < ToastLevels.Count)
            _ = _manager.SetPreference(PrefKey.ToastLevel, ToastLevels[index].Value);
    }

    /// <summary>An interval picked: saved, and every open tab's timer follows it.</summary>
    private void OnIntervalChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_showing && _interval.SelectedIndex is int index && index >= 0 && index < Intervals.Count)
            _ = _manager.SetPreference(PrefKey.AutoFetchMinutes, Intervals[index]);
    }
}
