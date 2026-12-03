// Settings › General, its fetch rows (task 8.1), ported from App/Settings/GeneralSettings.swift at 24127bc: "Fetch
// automatically" (the interval, offeredAutoFetchMinutes) and "Prune on fetch" in the "Pull and fetch" group; and the
// "Notifications" group's "Operation toasts" (All / Errors only, GeneralSettings.swift 17 and 83 at 888c259). Each
// change is saved at once (WindowManager.SetPreference), every open tab follows the interval and every window's toasts
// the level. The other General rows (default profile, pull, auto-stash, submodules, merge tool, git, onboarding) come
// with M6 and M11.
using Histq.App.Repo;
using Histq.App.Shell;
using Histq.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Histq.App.Settings;

internal static partial class SettingsPanes
{
    static partial void CreateGeneral(SettingsWindow window, ref UIElement? pane) => pane = new GeneralFetchPane(window.Manager);
}

/// <summary>
/// Settings › General's fetch and notification rows. The three preferences are read off the UI thread (a read may wait
/// for a preference write): skeleton cards show until they are, then the groups with their controls set, and only then
/// are the controls followed, so showing a value never writes it back. A stored interval that is not offered (a
/// hand-written one, which auto-fetch reads as off) selects nothing, as on the Mac, and is left as it is. The toast
/// level stores the Mac's "all" / "errors"; any other stored value shows as All (ToastLevel.current). UI thread.
/// </summary>
internal sealed class GeneralFetchPane : StackPanel
{
    /// <summary>The intervals offered, in minutes, Off (0) first (GeneralSettings.offeredAutoFetchMinutes).</summary>
    private static readonly IReadOnlyList<int> Intervals = [0, .. RepoTabSession.OfferedAutoFetchMinutes];

    /// <summary>The toast levels offered, as stored (ToastLevel.allCases), and their titles.</summary>
    private static readonly IReadOnlyList<(string Value, string Title)> ToastLevels =
        [("all", "All"), ("errors", "Errors only")];

    private readonly WindowManager _manager;
    private readonly Border _skeleton = SettingsRows.SkeletonCard(2);
    private readonly Border _notificationsSkeleton = SettingsRows.SkeletonCard(1);
    private readonly StackPanel _group;
    private readonly StackPanel _notifications;
    private readonly ComboBox _interval = new() { MinWidth = 120 };
    private readonly ToggleSwitch _prune = SettingsRows.Switch("Prune on fetch");
    private readonly ComboBox _toastLevel = new() { MinWidth = 120 };

    internal GeneralFetchPane(WindowManager manager)
    {
        _manager = manager;
        Spacing = SettingsWindow.CardSpacing;
        AutomationProperties.SetName(_interval, "Fetch automatically");
        foreach (int minutes in Intervals)
            _interval.Items.Add(minutes == 0 ? "Off" : $"{minutes} min");

        _group = SettingsRows.Group("Pull and fetch", null, out StackPanel rows);
        rows.Children.Add(SettingsRows.Row("Fetch automatically",
            "Fetches all remotes of each open tab at this interval, every 3 minutes by default. The repo's own hooks and "
            + "credential helpers never run in an automatic fetch.", _interval));
        rows.Children.Add(SettingsRows.Divider());
        rows.Children.Add(SettingsRows.Row("Prune on fetch",
            "Removes remote branches that no longer exist on their remote.", _prune));
        _group.Visibility = Visibility.Collapsed;

        AutomationProperties.SetName(_toastLevel, "Operation toasts");
        foreach ((string _, string title) in ToastLevels)
            _toastLevel.Items.Add(title);
        _notifications = SettingsRows.Group("Notifications", null, out StackPanel notificationRows);
        notificationRows.Children.Add(SettingsRows.Row("Operation toasts",
            "A short card at the bottom right after a push, pull, fetch, commit or other operation, where an error shows "
            + "with its details. Errors only hides the successes.", _toastLevel));
        _notifications.Visibility = Visibility.Collapsed;

        Children.Add(_skeleton);
        Children.Add(_group);
        Children.Add(_notificationsSkeleton);
        Children.Add(_notifications);
        _ = LoadAsync();
    }

    /// <summary>Reads the three preferences off the UI thread, shows them, then follows the controls. Never
    /// throws.</summary>
    private async Task LoadAsync()
    {
        Preferences preferences = _manager.Preferences;
        int minutes;
        bool prune;
        string? level;
        try
        {
            (minutes, prune, level) = await Task.Run(() =>
                (preferences.Get<int>(PrefKey.AutoFetchMinutes), preferences.Get<bool>(PrefKey.PruneOnFetch),
                    preferences.Get<string>(PrefKey.ToastLevel)));
        }
        catch (Exception error)
        {
            CrashLog.Recovered("GeneralFetchPane (defaults shown)", error);
            (minutes, prune, level) = ((int)PrefKey.AutoFetchMinutes.Default, (bool)PrefKey.PruneOnFetch.Default,
                (string)PrefKey.ToastLevel.Default);
        }

        int index = -1;
        for (int at = 0; at < Intervals.Count; at++)
        {
            if (Intervals[at] == minutes)
                index = at;
        }

        _interval.SelectedIndex = index;
        _prune.IsOn = prune;
        _interval.SelectionChanged += OnIntervalChanged;
        _prune.Toggled += (_, _) => _ = _manager.SetPreference(PrefKey.PruneOnFetch, _prune.IsOn);
        _skeleton.Visibility = Visibility.Collapsed;
        _group.Visibility = Visibility.Visible;

        _toastLevel.SelectedIndex = string.Equals(level, ToastLevels[1].Value, StringComparison.Ordinal) ? 1 : 0;
        _toastLevel.SelectionChanged += OnToastLevelChanged;
        _notificationsSkeleton.Visibility = Visibility.Collapsed;
        _notifications.Visibility = Visibility.Visible;
    }

    /// <summary>A level picked: saved, and every window's toasts follow it (ToastHost.FollowLevel).</summary>
    private void OnToastLevelChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_toastLevel.SelectedIndex is int index && index >= 0 && index < ToastLevels.Count)
            _ = _manager.SetPreference(PrefKey.ToastLevel, ToastLevels[index].Value);
    }

    /// <summary>An interval picked: saved, and every open tab's timer follows it.</summary>
    private void OnIntervalChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_interval.SelectedIndex is int index && index >= 0 && index < Intervals.Count)
            _ = _manager.SetPreference(PrefKey.AutoFetchMinutes, Intervals[index]);
    }
}
